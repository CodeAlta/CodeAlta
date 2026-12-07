/** What the host told the model about memory with a user message: a change of mode, and how many memories it recalled. */
export type MemoryNote = Readonly<{ mode: string | null; recalled: number }>;

/** Reads the memory note of a history row; undefined when it has none, or one that says nothing. */
export function readMemoryNote(value: unknown): MemoryNote | undefined {
  if (!value || typeof value !== "object") return undefined;
  const { mode, recalled } = value as Record<string, unknown>;
  const note = { mode: typeof mode === "string" && mode ? mode : null, recalled: typeof recalled === "number" && recalled > 0 ? Math.floor(recalled) : 0 };
  return note.mode || note.recalled ? note : undefined;
}

/**
 * Whether a command is one of `alta memory`: the call of the `alta` tool whose first word is `memory`, or a shell
 * command that starts with `alta memory`.
 */
export function isMemoryCommand(tool: string | null | undefined, command: string | null | undefined): boolean {
  if (!command) return false;
  const text = command.trimStart();
  // The tool as CodeAlta names it, or as an MCP client does (`mcp__codealta__alta`).
  return tool && /(?:^|__)alta$/u.test(tool) ? /^(?:alta\s+)?memory(?:\s|$)/u.test(text) : /^alta(?:\.exe)?\s+memory(?:\s|$)/u.test(text);
}
