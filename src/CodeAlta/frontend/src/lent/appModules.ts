/** A module of the application's own build that a built-in plugin names with `PluginScript.App(name)`: a canvas, a dialog or a card written in the frontend. */
export type AppModule = Readonly<{
  /** The name the plugin gives to `PluginScript.App`: lowercase letters, digits and `-`, starting with a letter. */
  name: string;
  /** The entry file, relative to the frontend folder. It exports a default component or `mount(root, alta)`, as every script does, and imports application code directly. */
  entry: string;
}>;

/**
 * The modules of the application's own build that built-in plugins load. Each is an entry of the Vite build that the plugin
 * `codealta:lent-modules` of `vite.config.ts` emits at `lib/app/<name>.js` and the application serves with its own files, sharing its chunks (and its
 * libraries) with the rest of the page: no import map is needed for it, and a module is loaded when a tab first shows it. Add a line to give a
 * built-in plugin a module (see "Application modules" in doc/development-guide.md); `appModules.test.ts` checks the list.
 */
export const appModules: readonly AppModule[] = [
  { name: "statistics", entry: "src/statistics/canvas.tsx" },
  { name: "artifacts", entry: "src/artifacts/catalog/canvas.tsx" },
  { name: "landing", entry: "src/landing/canvas.tsx" },
  { name: "search", entry: "src/search/canvas/canvas.tsx" },
  { name: "fleet", entry: "src/fleet/canvas/canvas.tsx" },
  { name: "models", entry: "src/modelServers/discover/canvas.tsx" },
  { name: "mobile", entry: "src/mobile/canvas/canvas.tsx" },
  { name: "mobile-settings", entry: "src/mobile/settings/settings.tsx" },
  { name: "browser-settings", entry: "src/browser/settings/settings.tsx" },
  { name: "artifact-design-system-editor", entry: "src/artifacts/designSystem/editor.tsx" },
  { name: "artifact-slides-editor", entry: "src/artifacts/slides/editor.tsx" },
];

/** The address of a module in the build output, relative to the application's origin. */
export const appModuleFile = (name: string): string => `lib/app/${name}.js`;
