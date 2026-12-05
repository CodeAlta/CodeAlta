import assert from "node:assert/strict";
import test from "node:test";
import {
  buildCssFontStack,
  categoryBadgeLabel,
  clearFailedFontPreviews,
  createAltaFontPickerHost,
  primaryFontFamily,
  requestFontPreview,
  resetFontPreviewCacheForTest,
  type FontPickerHost,
} from "./fontPickerModel";

test("fontPickerModel formats CSS stacks, extracts primary family names, and labels categories", () => {
  assert.equal(buildCssFontStack("Fraunces", "serif"), "Fraunces, Georgia, 'Times New Roman', serif");
  assert.equal(buildCssFontStack("JetBrains Mono", "monospace"), "'JetBrains Mono', 'Cascadia Code', ui-monospace, monospace");
  assert.equal(buildCssFontStack("Plus Jakarta Sans", "sans-serif"), "'Plus Jakarta Sans', -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, sans-serif");
  assert.equal(buildCssFontStack("Caveat", "handwriting"), "Caveat, cursive, sans-serif");

  assert.equal(primaryFontFamily('"Fraunces", Georgia, serif'), "Fraunces");
  assert.equal(primaryFontFamily("'Plus Jakarta Sans', system-ui, sans-serif"), "Plus Jakarta Sans");
  assert.equal(primaryFontFamily("Inter, system-ui, sans-serif"), "Inter");
  assert.equal(primaryFontFamily(""), "");

  assert.equal(categoryBadgeLabel("sans-serif"), "Sans");
  assert.equal(categoryBadgeLabel("serif"), "Serif");
  assert.equal(categoryBadgeLabel("display"), "Display");
  assert.equal(categoryBadgeLabel("monospace"), "Mono");
  assert.equal(categoryBadgeLabel("handwriting"), "Script");
});

test("createAltaFontPickerHost forwards catalog, preview, install, and importFile calls over alta.rpc", async () => {
  const calls: Array<{ name: string; input: unknown }> = [];
  const rpc = {
    invoke: async (name: string, input?: unknown) => {
      calls.push({ name, input });
      if (name === "artifact.fonts.catalog") {
        return {
          status: "ok",
          fonts: [{ id: "fraunces", family: "Fraunces", category: "serif", weights: [400, 700], styles: ["normal"], variable: true, curated: true }],
          totalCount: 1,
          source: "remote",
          offline: false,
          localFonts: ["Fraunces"],
        };
      }
      if (name === "artifact.fonts.preview") {
        return { fontId: "fraunces", family: "Fraunces", format: "woff2", dataBase64: "d09GMg==" };
      }
      if (name === "artifact.fonts.install") {
        return { status: "ok", id: "fraunces", family: "Fraunces", stack: '"Fraunces", Georgia, serif', files: ["assets/fonts/fraunces-400.woff2"], localFonts: ["Fraunces"] };
      }
      if (name === "artifact.fonts.importFile") {
        return { status: "ok", family: "Brand Sans", stack: '"Brand Sans", system-ui, sans-serif', files: ["assets/fonts/brand-sans.woff2"] };
      }
      return { status: "unavailable" };
    },
  };

  const host: FontPickerHost = createAltaFontPickerHost(rpc);
  const catalog = await host.catalog({ query: "frau", category: "serif", limit: 20 });
  assert.equal(catalog.status, "ok");
  assert.equal(catalog.fonts.length, 1);
  assert.deepEqual(catalog.localFonts, ["Fraunces"]);

  const preview = await host.preview("fraunces");
  assert.ok(preview);
  assert.equal(preview.dataBase64, "d09GMg==");

  const installed = await host.install("fraunces", { weights: [400, 700] });
  assert.equal(installed.status, "ok");
  assert.equal(installed.stack, '"Fraunces", Georgia, serif');

  const imported = await host.importFile!();
  assert.equal(imported.status, "ok");
  assert.equal(imported.family, "Brand Sans");

  assert.deepEqual(calls.map(c => c.name), [
    "artifact.fonts.catalog",
    "artifact.fonts.preview",
    "artifact.fonts.install",
    "artifact.fonts.importFile",
  ]);
});

test("clearFailedFontPreviews allows retrying a transiently failed preview without duplicating requests", async () => {
  resetFontPreviewCacheForTest();
  const prevFontFace = (globalThis as Record<string, unknown>).FontFace;
  const prevDocument = (globalThis as Record<string, unknown>).document;
  const addedFaces: unknown[] = [];
  (globalThis as Record<string, unknown>).FontFace = class FakeFontFace {
    family: string;
    constructor(family: string) { this.family = family; }
    async load() { return this; }
  };
  (globalThis as Record<string, unknown>).document = { fonts: { add: (f: unknown) => addedFaces.push(f) } };
  try {
    let calls = 0;
    let succeed = false;
    const host: FontPickerHost = {
      catalog: async () => ({ status: "ok", fonts: [], totalCount: 0, source: "remote", offline: false, localFonts: [] }),
      preview: async () => {
        calls++;
        return succeed ? { fontId: "fraunces", family: "Fraunces", format: "woff2", dataBase64: "d09GMg==", fromCache: false } : null;
      },
      install: async () => ({ status: "unavailable" }),
    };

    requestFontPreview("fraunces", host);
    await new Promise(r => setTimeout(r, 20));
    assert.equal(calls, 1);

    // Still cached as failed until cleared.
    requestFontPreview("fraunces", host);
    await new Promise(r => setTimeout(r, 20));
    assert.equal(calls, 1);

    // Clearing failed previews lets the next reopen retry and succeed.
    succeed = true;
    clearFailedFontPreviews();
    requestFontPreview("fraunces", host);
    await new Promise(r => setTimeout(r, 20));
    assert.equal(calls, 2);
    assert.equal(addedFaces.length, 1);

    // Once loaded, clearFailedFontPreviews preserves loaded state (no duplicate fetch).
    clearFailedFontPreviews();
    requestFontPreview("fraunces", host);
    await new Promise(r => setTimeout(r, 20));
    assert.equal(calls, 2);
  } finally {
    resetFontPreviewCacheForTest();
    if (prevFontFace === undefined) delete (globalThis as Record<string, unknown>).FontFace;
    else (globalThis as Record<string, unknown>).FontFace = prevFontFace;
    if (prevDocument === undefined) delete (globalThis as Record<string, unknown>).document;
    else (globalThis as Record<string, unknown>).document = prevDocument;
  }
});
