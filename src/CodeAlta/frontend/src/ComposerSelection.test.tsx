import assert from "node:assert/strict";
import test from "node:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { ComposerModelPicker } from "./ComposerModelPicker";
import { ComposerSelectionFields, ReasoningSlider } from "./ComposerSelection";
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

test("ComposerModelPicker renders Probing… with a spinner while probing and suppresses missing warning", () => {
  const never = () => assert.fail("rendering must not act");
  const markup = renderToStaticMarkup(createElement(ShellLanguageContext.Provider,
    { value: { locale: "en", choice: "en", setLanguage: never } },
    createElement(ComposerModelPicker, {
      id: "composer-model-test",
      value: "old-model",
      models: [{ id: "other", name: "Other" }],
      probing: true,
      onChange: never,
    })));
  assert.match(markup, /Probing…/);
  assert.match(markup, /activity-spinner/);
  assert.match(markup, /data-probing="true"/);
  assert.doesNotMatch(markup, /data-missing/);
  assert.match(markup, /disabled=""/);
});

test("ComposerSelectionFields surfaces pending updates and probing state on the collapsed chip", () => {
  const never = () => assert.fail("rendering must not act");
  const render = (phase: "idle" | "updating" | "probing", version: string | null) => renderToStaticMarkup(createElement(ShellLanguageContext.Provider,
    { value: { locale: "en", choice: "en", setLanguage: never } },
    createElement(ComposerSelectionFields, {
      sessionId: "s1",
      agent: createElement("span"),
      provider: createElement("span"),
      model: createElement("span"),
      reasoning: createElement("span"),
      summary: { agent: "Default", provider: "Antigravity", model: phase === "probing" ? "Probing…" : "Gemini", reasoning: null },
      providerUpdate: { version, phase, message: null, received: null, total: null, error: null, onUpdate: never },
    })));
  const pending = render("idle", "1.0.2");
  assert.match(pending, /composer-selection-update/);
  assert.match(pending, /Update to 1\.0\.2/);
  const probing = render("probing", null);
  assert.match(probing, /data-phase="probing"/);
  assert.match(probing, /activity-spinner/);
  assert.match(probing, /Probing…/);
});
