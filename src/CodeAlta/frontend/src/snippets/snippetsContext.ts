import { createContext, useContext } from "react";
import type { SnippetItem, SnippetMutationResponse } from "#neoastra";
import type { SnippetScope } from "./snippetModel";

export type SnippetsPopupOptions = Readonly<{
  mode?: "browse" | "add";
  presetShortcut?: number | null;
  presetBody?: string;
  presetTitle?: string;
  presetScope?: SnippetScope;
}>;

export type SnippetsController = Readonly<{
  available: boolean;
  epoch: string | null;
  projectId: string | null;
  projectName: string | null;
  spaceId: string | null;
  spaceName: string | null;
  items: readonly SnippetItem[];
  loading: boolean;
  refresh: () => void;
  save: (input: {
    scope: SnippetScope;
    id?: string | null;
    title: string;
    body: string;
    shortcut?: number | null;
    expectedRevision?: string | null;
    replaceShortcut?: boolean;
  }) => Promise<SnippetMutationResponse>;
  remove: (snippet: SnippetItem, displaced: SnippetItem | null) => Promise<SnippetMutationResponse>;
  move: (snippet: SnippetItem, displaced: SnippetItem | null, targetScope: SnippetScope, title: string) => Promise<SnippetMutationResponse>;
  openSettings: () => void;
  openPopup: (options?: SnippetsPopupOptions) => void;
}>;

export const SnippetsContext = createContext<SnippetsController | null>(null);

export function useSnippetsContext(): SnippetsController | null {
  return useContext(SnippetsContext);
}
