import { useEffect, useState } from "react";
import type { ApplicationLogsErrors, ApplicationLogsRequest } from "#neoastra";

/** Sent to the window when the host says that the log has a first error the user has not looked at, or none any more. */
export const logErrorsEvent = "codealta:log-errors";

/** Whether the log has an error the user has not looked at, as the host says it; false without a host to ask. */
export function useUnseenLogErrors(read: ((request: ApplicationLogsRequest) => Promise<ApplicationLogsErrors>) | null | undefined, hostEpoch: string | null | undefined): boolean {
  const [unseen, setUnseen] = useState(false);
  useEffect(() => {
    if (!read || !hostEpoch) return;
    let asked = 0, ended = false;
    // Answers may come back out of order: the one to the last question counts.
    const ask = () => {
      const question = ++asked;
      void read({}).then(answer => { if (!ended && question === asked) setUnseen(answer.unseen); }, () => { /* The host is gone: what was known stays. */ });
    };
    ask();
    window.addEventListener(logErrorsEvent, ask);
    return () => { ended = true; window.removeEventListener(logErrorsEvent, ask); };
  }, [read, hostEpoch]);
  return unseen;
}
