// Disposable page: a prompt (a text area) with the `/` skill picker of the composers and three skills, one of a folder of
// Claude Code and one whose SKILL.md hints what goes with it. Driven by
// skillPicker.browser.test.ts through the keyboard; `#refreshes` counts the times the picker asked for the skills again.
// The text area holds its own text, as the editor of the composer does: the picker writes in it, React does not.
import { StrictMode, useMemo, useRef, useState } from "react";
import { createRoot } from "react-dom/client";
import { SkillPromptPicker } from "./SkillPromptPicker";
import { PromptTriggerDelayContext } from "./promptPicker";
import { SkillChoicesContext, type SkillChoices } from "./skillMentions";
import type { PromptInput } from "./PromptEditor";
import { dismissDialogsOnOutsidePress } from "./modalDialogs";

const skills = [
  { name: "grilling", title: "Grilling", description: "Grill the user about a plan.", source: "UserCommon" },
  { name: "grill-me", title: "Grill me", description: "A relentless interview.", source: "UserClaude" },
  { name: "tdd", title: "TDD", description: "Test-driven development.", source: "Builtin", argumentHint: "[feature]" },
];

document.documentElement.classList.add("bp6-dark");
// As the application does: a press outside a modal window dismisses it.
dismissDialogsOnOutsidePress(document);

function Fixture() {
  const input = useRef<HTMLTextAreaElement>(null);
  const [refreshes, setRefreshes] = useState(0);
  const [delay, setDelay] = useState(() => Number(new URLSearchParams(location.search).get("delay") ?? "0") || 0);
  const queue = useRef<((value: boolean) => void)[]>([]);
  Object.assign(window, {
    setDelay,
    pendingCanBegin: () => queue.current.length,
    resolveCanBegin: (index: number, value: boolean) => { const fn = queue.current[index]; if (fn) { queue.current[index] = () => {}; fn(value); } },
    resetCanBeginGate: () => { queue.current = []; },
  });
  const choices = useMemo<SkillChoices>(() => ({ skills, refresh: () => setRefreshes(value => value + 1), mentions: async () => [],
    // The host of the fixture: a `/` after a backtick left open is in code; it answers after a moment, as a host does.
    // When `window.gateCanBegin` is true, tests manually control resolution order for race testing.
    canBegin: (text, at) => (window as Window & { gateCanBegin?: boolean }).gateCanBegin
      ? new Promise<boolean>(resolve => { queue.current.push(resolve); })
      : new Promise(resolve => setTimeout(() => resolve(text.slice(0, at).split("`").length % 2 === 1), 30)) }), []);
  return <PromptTriggerDelayContext.Provider value={delay}><SkillChoicesContext.Provider value={choices}>
    <output id="refreshes">{refreshes}</output>
    <button id="other" type="button">Other</button>
    <textarea id="prompt" ref={input} />
    <SkillPromptPicker edit={text => { if (input.current) input.current.value = text; }} input={input as React.RefObject<PromptInput | null>} />
  </SkillChoicesContext.Provider></PromptTriggerDelayContext.Provider>;
}
// Under StrictMode, as in the application: React then runs each effect of a new component twice.
createRoot(document.getElementById("root")!).render(<StrictMode><Fixture /></StrictMode>);
