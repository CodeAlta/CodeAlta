import { useEffect, useState } from "react";
import { modalDialogOpen } from "./modalDialogs";

/** Give the keyboard back to the prompt that opened a popover, unless it has gone elsewhere. */
export function usePromptFocusReturn() {
  const [origin] = useState(() => document.activeElement instanceof HTMLElement && document.activeElement.closest("#session-prompt") ? document.activeElement : null);
  useEffect(() => () => {
    if (origin) requestAnimationFrame(() => {
      if (origin.isConnected && origin.getClientRects().length && document.activeElement === document.body && !modalDialogOpen()) origin.focus({ preventScroll: true });
    });
  }, [origin]);
  return origin;
}
