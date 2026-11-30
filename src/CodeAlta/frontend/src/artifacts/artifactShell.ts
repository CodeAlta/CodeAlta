import { createContext } from "react";
import type { SessionStartRequest } from "../sessionSettings/sessionSettings";
import type { ArtifactTypeCard } from "./ArtifactTypeChoice";

/** Lightweight visual/text preview for an artifact catalog card. */
export type ArtifactCardPreview = Readonly<{
  bannerDataUrl: string | null;
  format: "html" | "markdown" | null;
  heading: string | null;
  lines: readonly string[];
}>;

/** Request to start creating a new artifact through the custom New Artifact dialog. */
export type StartNewArtifactRequest = Readonly<{
  typeId?: string | null;
  projectId?: string | null;
  /** When true, focuses the Title field instead of the Prompt field (e.g. "Create blank"). */
  blank?: boolean;
}>;

/** Request to open an artifact in Artifact Mode: dedicated session (left) side-by-side with the live artifact tab (right). */
export type OpenArtifactModeRequest = Readonly<{
  sessionKind?: string;
  folder: string;
  title?: string | null;
  /** Repository project id that holds this artifact (or null). */
  projectId?: string | null;
  /** Sub-project id of this artifact in the workspace catalog, when known. */
  subProjectId?: string | null;
  typeId?: string | null;
  agentPromptId?: string | null;
  /** Optional provider/model/reasoning/prompt/permission/sandbox settings chosen via the shared Agent chip. */
  sessionSettings?: SessionStartRequest | null;
  /** Optional prompt to send immediately once the artifact session is ready. */
  initialPrompt?: string | null;
}>;

/** Result of a shell-level rename or delete mutation. */
export type ArtifactMutationResult = Readonly<{ ok: boolean; error?: string | null }>;

/**
 * What the CodeAlta Desktop shell exposes to the Artifacts catalog canvas, ArtifactTab, and Explorer rows
 * so every entry point shares the exact same New Artifact dialog, Artifact Mode split workflow, rename/delete
 * synchronization, and card previews.
 */
export type ArtifactShellApi = Readonly<{
  startNewArtifact(request?: StartNewArtifactRequest): void;
  openArtifactMode(request: OpenArtifactModeRequest): Promise<boolean>;
  openArtifactTab(request: Readonly<{ folder: string; title?: string | null; projectId?: string | null; beside?: boolean }>): void;
  openArtifactFiles?(folder: string, title: string, projectId: string | null): void;
  renameArtifact(folder: string, title: string, description?: string | null): Promise<ArtifactMutationResult>;
  deleteArtifact(folder: string, deleteFiles: boolean): Promise<ArtifactMutationResult>;
  cardPreview(folder: string): Promise<ArtifactCardPreview | null>;
  typesFor(projectPath: string | null): Promise<readonly ArtifactTypeCard[]>;
  /** Fires whenever an artifact was created, renamed, or deleted via the shell so open catalog tabs refresh. */
  version: number;
}>;

export const ArtifactShellContext = createContext<ArtifactShellApi | null>(null);
