import assert from "node:assert/strict";
import test from "node:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { ComposerProviderPicker } from "./ComposerProviderPicker";
import { ProviderBrandsContext, type ProviderBrands } from "./ProviderIcon";
import { createModelPickerPreferences } from "./modelPicker";

const localBrands: ProviderBrands = new Map([
  ["claude", { key: "claude", type: "anthropic", name: "Claude Local" }],
]);
const preferences = createModelPickerPreferences(null);

test("a remote provider picker names the node's provider and never leaks a colliding local provider name", () => {
  const render = (props: Parameters<typeof ComposerProviderPicker>[0]) =>
    renderToStaticMarkup(createElement(ProviderBrandsContext.Provider, { value: localBrands },
      createElement(ComposerProviderPicker, props)));

  // While loading, uses the remote machine's provider name instead of the local ProviderBrandsContext name.
  const loading = render({
    id: "remote-provider-loading", value: "claude", providers: [], loading: true,
    machineProvider: true, currentName: "Claude on Workstation", preferences, readFavorites: () => assert.fail("local favorites"), onChange: () => { },
  });
  assert.match(loading, /Claude on Workstation/);
  assert.doesNotMatch(loading, /Claude Local/);

  // When unlisted (e.g. older node unsupported), keeps the remote machine's provider name.
  const unlisted = render({
    id: "remote-provider-unlisted", value: "claude", providers: [], loading: false, unlisted: "Unavailable",
    machineProvider: true, currentName: "Claude on Workstation", preferences, readFavorites: () => assert.fail("local favorites"), onChange: () => { },
  });
  assert.match(unlisted, /Claude on Workstation · Unavailable/);
  assert.doesNotMatch(unlisted, /Claude Local/);

  // When loaded, shows the provider name returned by the remote node.
  const loaded = render({
    id: "remote-provider-loaded", value: "claude",
    providers: [{ id: "claude", name: "Claude on Workstation", type: "claude-code" }, { id: "codex", name: "Codex on Workstation", type: "codex-cli" }],
    loading: false, machineProvider: true, currentName: "Claude on Workstation", preferences, readFavorites: () => assert.fail("local favorites"), onChange: () => { },
  });
  assert.match(loaded, /Claude on Workstation/);
  assert.doesNotMatch(loaded, /Claude Local/);
});
