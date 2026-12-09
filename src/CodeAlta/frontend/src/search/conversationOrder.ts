/**
 * How the conversations the search window finds are ordered: by how well they match, by how well they match with a little more
 * for the newer, or the newest first. The window remembers the last choice, and starts on the second.
 */
export type ConversationOrder = "relevance" | "recent" | "newest";
export const conversationOrders: readonly ConversationOrder[] = ["relevance", "recent", "newest"];
export const defaultConversationOrder: ConversationOrder = "recent";
export const conversationOrderKey = "codealta.desktop.search.conversationOrder.v1";

/** The order that was kept, or the default when nothing was kept, or the storage cannot be read, or holds something else. */
export function restoreConversationOrder(read: () => string | null): ConversationOrder {
  try {
    const value = read();
    return conversationOrders.find(order => order === value) ?? defaultConversationOrder;
  } catch { return defaultConversationOrder; }
}

/** Keeps an order for the next start; false when the storage refuses. */
export function persistConversationOrder(write: (value: string) => void, order: ConversationOrder): boolean {
  try { write(order); return true; } catch { return false; }
}
