const r = String.raw;
// KaTeX's terminal commands print their argument even with trust disabled. Consume it without
// expanding it or writing it to the console, including when a formula uses an alias.
const discard = { tokens: [], numArgs: 1 };
export const builtInMacros = Object.freeze({
  [r`\message`]: discard,
  [r`\errmessage`]: discard,
  [r`\show`]: discard,
  // Commands that models write and KaTeX does not have. KaTeX does not number equations.
  [r`\DeclareMathOperator`]: r`\gdef#1{\operatorname{#2}}`,
  [r`\label`]: r`\vphantom{#1}`,
  [r`\abs`]: r`\left\lvert #1 \right\rvert`,
  [r`\norm`]: r`\left\lVert #1 \right\rVert`,
  [r`\dv`]: r`\frac{\mathrm{d}#1}{\mathrm{d}#2}`,
  [r`\pdv`]: r`\frac{\partial #1}{\partial #2}`,
});
