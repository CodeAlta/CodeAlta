import { createContext } from "react";
import type { MarkdownLinkScope } from "../markdownLinks";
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
  initialUses?: Readonly<Record<string, string>> | null;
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
  openArtifactFiles?(folder: string, title: string, projectId: string | null, entry?: string | null, line?: number | null): void;
  /** Resolves a `MarkdownLinkScope` for a Markdown file inside an artifact folder so inline images/links resolve relative to it. */
  resolveLinkScope?(folder: string, projectId: string | null | undefined, entry?: string | null): MarkdownLinkScope | null;
  renameArtifact(folder: string, title: string, description?: string | null): Promise<ArtifactMutationResult>;
  deleteArtifact(folder: string, deleteFiles: boolean): Promise<ArtifactMutationResult>;
  /** Force-renders `card/banner.jpg` for an artifact and invalidates its cached catalog preview. */
  refreshBanner?(folder: string): Promise<ArtifactMutationResult & Readonly<{ status?: string }>>;
  cardPreview(folder: string, options?: Readonly<{ fresh?: boolean }>): Promise<ArtifactCardPreview | null>;
  invalidatePreview?(folder?: string): void;
  typesFor(projectPath: string | null): Promise<readonly ArtifactTypeCard[]>;
  /** Requests that the open Artifacts catalog focus and filter to a specific project. */
  catalogFilter?: Readonly<{ projectId: string; requestId: number }> | null;
  /** Fires whenever an artifact was created, renamed, deleted, or its banner updated via the shell so open catalog tabs refresh. */
  version: number;
}>;

export const ArtifactShellContext = createContext<ArtifactShellApi | null>(null);
