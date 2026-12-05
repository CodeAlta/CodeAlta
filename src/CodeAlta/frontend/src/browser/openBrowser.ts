import { createContext } from "react";

/**
 * Opens the built-in browser of a session beside it: with an address, in a new tab of it; without one, as it is. Null
 * where the window has no built-in browser, or does not own the session.
 */
export const OpenBrowserContext = createContext<((sessionId: string, address?: string | null) => void) | null>(null);
