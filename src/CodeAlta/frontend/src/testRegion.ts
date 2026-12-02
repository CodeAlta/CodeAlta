/**
 * Gives a test the regional format of a United States system, whatever the system it runs on.
 *
 * `formatLocale` follows the regional format of the system when it speaks the language of the application, so a
 * test that writes `$1,234.50` or `Oct 8, 2026` would pass on a US machine and fail on one set to English (Europe),
 * which writes `1,234.50 US$` and `8 Oct 2026`. The browser has no switch for it: `--lang` and
 * `Emulation.setLocaleOverride` leave the default locale of `Intl` as the system has it. Only the construction
 * without a locale is redirected, the one `formatLocale` reads; a format given a locale is untouched.
 */
export const regionalFormatScript = (regional = "en-US"): string => `(() => {
  const original = Intl.DateTimeFormat;
  Intl.DateTimeFormat = new Proxy(original, { construct: (target, args, newTarget) =>
    Reflect.construct(target, args[0] === undefined ? [${JSON.stringify(regional)}, args[1]] : args, newTarget) });
})();`;

/**
 * Pins the regional format for a test file, at its top: `node --test` runs each file in a process of its own, so
 * nothing else is changed. A page is given {@link regionalFormatScript} instead.
 */
export function pinRegionalFormat(regional = "en-US"): void {
  (0, eval)(regionalFormatScript(regional));
}
