import assert from "node:assert/strict";
import test from "node:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import type { BootStatus } from "#neoastra";
import { AboutSettings, runtimeFacts, type AboutRuntime } from "./AboutDialog";
import { locales, translate, type Locale } from "./localization";
import { ShellLanguageContext } from "./shellLanguage";

const status: BootStatus = { state: "owned", hostAvailable: true, hostEpoch: "epoch", productName: "CodeAlta", version: "5.0.0+build.9",
  commandReviewEnabled: false, ownedAsksEnabled: false, ownedUserInputEnabled: false, developerMode: false, configRecovery: false, providerSetup: false, closing: null };
// A tool installed for the user, run by a .NET of the account while the system has another one.
const runtime: AboutRuntime = { version: "11.0.2", fullVersion: "11.0.2", directory: "/Users/me/.dotnet/shared/Microsoft.NETCore.App/11.0.2", dotnetRoot: "/Users/me/.dotnet",
  executable: "/Users/me/.dotnet/tools/alta" };
const about = (locale: Locale, value: AboutRuntime | null | undefined) => renderToStaticMarkup(createElement(ShellLanguageContext.Provider,
  { value: { locale, choice: locale, setLanguage: () => assert.fail("rendering changes no language") } },
  createElement(AboutSettings, { status, bootError: false, demo: false, runtime: value })));
const facts = (markup: string) => [...markup.matchAll(/<div data-runtime-fact=""><dt>(.*?)<\/dt><dd>(.*?)<\/dd><\/div>/gu)].map(match => [match[1], match[2]]);

test("About lists which .NET the application runs with: the runtime, its folder, its installation and the program", () => {
  assert.deepEqual(runtimeFacts(runtime), [[".NET runtime", "11.0.2"], ["Runtime folder", runtime.directory], [".NET installation", runtime.dotnetRoot], ["Executable", runtime.executable]]);
  // Only what the host said: nothing before it answered, nothing where it could not tell, nothing that is no plain text.
  assert.deepEqual(runtimeFacts(null), []);
  assert.deepEqual(runtimeFacts(undefined), []);
  assert.deepEqual(runtimeFacts({ version: "11.0.2", fullVersion: null, directory: null, dotnetRoot: " ", executable: "bad\npath" }), [[".NET runtime", "11.0.2"]]);
  // A preview says so: the three numbers it shares with the release are not what is shown.
  assert.equal(runtimeFacts({ ...runtime, version: "11.0.0", fullVersion: "11.0.0-rc.1.25451.107" })[0][1], "11.0.0-rc.1.25451.107");
  // A path is never left out for its length: the long paths of Windows are paths too.
  const long = `C:\\${"a-long-folder\\".repeat(600)}alta.exe`;
  assert.ok(long.length > 8000);
  assert.equal(runtimeFacts({ ...runtime, executable: long })[3][1], long);
  // A Windows path is shown as it is.
  assert.equal(runtimeFacts({ ...runtime, dotnetRoot: "C:\\Program Files\\dotnet" })[2][1], "C:\\Program Files\\dotnet");
});

test("the rows of the .NET follow the mode on the About page, with their labels in every language and their values as they are", () => {
  for (const locale of locales) {
    const markup = about(locale, runtime);
    assert.deepEqual(facts(markup), [[translate(locale, ".NET runtime"), "11.0.2"], [translate(locale, "Runtime folder"), runtime.directory],
      [translate(locale, ".NET installation"), runtime.dotnetRoot], [translate(locale, "Executable"), runtime.executable]], locale);
    assert.ok(markup.indexOf(`<dt>${translate(locale, "Mode")}</dt>`) < markup.indexOf("data-runtime-fact"), locale);
    if (locale !== "en") for (const key of ["Runtime folder", ".NET installation", "Executable", "Copy the details"] as const) assert.notEqual(translate(locale, key), key, `${locale} ${key}`);
    // One button copies the details of the page.
    assert.match(markup, new RegExp(`<button[^>]*class="[^"]*tool-copy[^"]*"[^>]*aria-label="${translate(locale, "Copy the details")}"`, "u"), locale);
  }
  // Without an answer of the host the page has no row for it.
  assert.deepEqual(facts(about("en", null)), []);
  assert.deepEqual(facts(about("en", undefined)), []);
});
