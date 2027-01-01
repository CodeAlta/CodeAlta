import assert from "node:assert/strict";
import test from "node:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import type { BootStatus, BootSystemInfo } from "#neoastra";
import { AboutSettings, systemFacts } from "./AboutDialog";
import { locales, translate, type Locale, type MessageKey } from "./localization";
import { ShellLanguageContext } from "./shellLanguage";

const status: BootStatus = { state: "owned", hostAvailable: true, hostEpoch: "epoch", productName: "CodeAlta", version: "5.0.0+build.9",
  commandReviewEnabled: false, ownedAsksEnabled: false, ownedUserInputEnabled: false, developerMode: false, configRecovery: false, providerSetup: false, closing: null };
// A tool installed for the user, run by a .NET of the account while the system has another one.
const values = [["CodeAlta", "5.0.0+build.9"], [".NET runtime", ".NET 11.0.0-rc.1.25451.107"], ["Runtime folder", "~/.dotnet/shared/Microsoft.NETCore.App/11.0.0-rc.1.25451.107"],
  [".NET installation", "C:\\Program Files\\dotnet"], ["Executable", "~/.dotnet/tools/alta"], ["Operating system", "EndeavourOS (Linux 7.3.10)"], ["Monitors", "2560x1440 at 164.958 Hz, scale 1"]] as const;
const system: BootSystemInfo = { status: "ok", facts: values.map(([label, value]) => ({ label, value })) };
const about = (locale: Locale, value: BootSystemInfo | null | undefined) => renderToStaticMarkup(createElement(ShellLanguageContext.Provider,
  { value: { locale, choice: locale, setLanguage: () => assert.fail("rendering changes no language") } },
  createElement(AboutSettings, { status, bootError: false, demo: false, system: value })));
const rows = (markup: string) => [...markup.matchAll(/<div data-system-fact=""><dt>(.*?)<\/dt><dd>(.*?)<\/dd><\/div>/gu)].map(match => [match[1].replaceAll("&#x27;", "'"), match[2]]);

test("About lists what the host said, with the names it knows in every language and the values as they are", () => {
  for (const locale of locales) {
    const markup = about(locale, system);
    // The version of CodeAlta has a row of its own above.
    assert.deepEqual(rows(markup), values.slice(1).map(([label, value]) => [translate(locale, label as MessageKey), value]), locale);
    assert.ok(markup.indexOf(`<dt>${translate(locale, "Mode")}</dt>`) < markup.indexOf("data-system-fact"), locale);
    if (locale !== "en") for (const key of ["Runtime folder", ".NET installation", "Executable", "Operating system", "Monitors", "Copy the details"] as const) assert.notEqual(translate(locale, key), key, `${locale} ${key}`);
    // One button copies the details of the page.
    assert.match(markup, new RegExp(`<button[^>]*class="[^"]*tool-copy[^"]*"[^>]*aria-label="${translate(locale, "Copy the details")}"`, "u"), locale);
  }
  // Without an answer of the host the page has no row for it. Until it comes, there are no details to copy.
  assert.deepEqual(rows(about("en", null)), []);
  assert.deepEqual(rows(about("en", undefined)), []);
  const disabled = (value: BootSystemInfo | null | undefined) => /<button[^>]*tool-copy[^>]* disabled=""/u.test(about("en", value));
  assert.deepEqual([null, undefined, system, { status: "failed", facts: [] }].map(disabled), [true, false, false, false]);
});

test("a fact without a translation is shown as the host names it, one that is no plain text is left out, and a long path is whole", () => {
  const long = `C:\\${"a-long-folder\\".repeat(600)}alta.exe`;
  const facts = [{ label: "Of a newer host", value: "x" }, { label: "toString", value: "y" }, { label: "GPU", value: "bad\ntext" }, { label: "Monitors", value: " " }, { label: "Executable", value: long }];
  facts.push({ label: "hidden\nlabel", value: "private" });
  assert.deepEqual(systemFacts({ status: "ok", facts }), [["Of a newer host", "x"], ["toString", "y"], ["Executable", long]]);
});
