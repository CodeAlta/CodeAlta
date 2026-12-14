import assert from "node:assert/strict";
import test from "node:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { ReasoningSlider } from "./ComposerSelection";
import { ShellLanguageContext } from "./shellLanguage";

test("Persistent is a separate choice, never a level above Max or an unverified stop", () => {
  const never = () => assert.fail("rendering must not act");
  const render = (efforts: string[], value = "Persistent", complete = false) => renderToStaticMarkup(createElement(ShellLanguageContext.Provider,
    { value: { locale: "en", choice: "en", setLanguage: never } },
    createElement(ReasoningSlider, { value, efforts, complete, onChange: never })));
  const offered = render(["Low", "Max", "Persistent"]);
  assert.match(offered, /<select/);
  assert.match(offered, /Persistent/);
  assert.match(render(["low", "persistent"]), /<option[^>]*selected=""[^>]*>persistent<\/option>/);
  assert.doesNotMatch(render(["low", "persistent"], "Low"), /Unverified/);
  assert.doesNotMatch(offered, /composer-reasoning-slider/);
  assert.doesNotMatch(render(["Low"]), /Persistent/);
  for (const complete of [true, false]) {
    const markup = render(["Low", "Persistent"], "High", complete);
    assert.match(markup, /<option[^>]*selected=""[^>]*>High · (Not used|Unverified)<\/option>/);
    assert.ok(markup.includes(complete ? "Not used" : "Unverified"));
  }
  assert.match(render(["Persistent"], "High"), /<select/);
});
