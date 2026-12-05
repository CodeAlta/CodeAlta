const validEnvName = /^[A-Za-z_][A-Za-z0-9_]*$/;

/**
 * The line that runs a command in the terminal of the user: PowerShell on Windows, a POSIX shell elsewhere, with its
 * environment variables set for it.
 */
export function terminalCommandLine(parts: readonly string[], environment: readonly Readonly<{ name: string; value: string }>[], windows: boolean): string {
  if (parts.length === 0) return "";
  const safeEnvironment = environment.filter(entry => validEnvName.test(entry.name) && !/[\r\n\0]/.test(entry.value));
  const safeParts = parts.map(part => part.replaceAll(/[\r\n\0]+/g, " "));
  if (windows) {
    // PowerShell parses ASCII and Unicode single-quote variants as string delimiters: double every one inside single quotes.
    const singleQuote = (value: string) => `'${value.replaceAll(/['\u2018\u2019\u201A\u201B]/g, "$&$&")}'`;
    const quote = (value: string) => /^[\w.:\\/@+=-]+$/.test(value) ? value : singleQuote(value);
    const variables = safeEnvironment.map(entry => `$env:${entry.name}=${singleQuote(entry.value)}; `).join("");
    // A quoted program is run with the call operator.
    const program = quote(safeParts[0]);
    return `${variables}${program.startsWith("'") ? `& ${program}` : program}${safeParts.slice(1).map(part => ` ${quote(part)}`).join("")}`;
  }

  const quote = (value: string) => /^[\w.:/@+=-]+$/.test(value) ? value : `'${value.replaceAll("'", `'\\''`)}'`;
  const variables = safeEnvironment.map(entry => `${entry.name}=${quote(entry.value)} `).join("");
  return `${variables}${safeParts.map(quote).join(" ")}`;
}
