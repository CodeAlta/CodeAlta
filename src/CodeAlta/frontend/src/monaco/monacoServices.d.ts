// The parts of Monaco its package ships without types: only what clipboardService.ts uses.
declare module "monaco-editor/platform/clipboard/browser/clipboardService.js" {
  export class BrowserClipboardService {
    constructor(layoutService: unknown, logService: unknown);
    protected installWebKitWriteTextWorkaround(): void;
  }
}
declare module "monaco-editor/platform/instantiation/common/descriptors.js" {
  export class SyncDescriptor<T> {
    constructor(ctor: new (...services: never[]) => T);
  }
}
declare module "monaco-editor/editor/standalone/browser/standaloneServices.js" {
  export const StandaloneServices: { initialize(overrides: Readonly<Record<string, unknown>>): unknown };
}
