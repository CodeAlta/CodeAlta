import { StandaloneServices } from "monaco-editor/editor/standalone/browser/standaloneServices.js";
import { BrowserClipboardService } from "monaco-editor/platform/clipboard/browser/clipboardService.js";
import { SyncDescriptor } from "monaco-editor/platform/instantiation/common/descriptors.js";

/**
 * The clipboard of Monaco, which writes only when something is copied.
 *
 * A copy calls `writeText(text)` of this service. Everywhere but in WebKit, that is `navigator.clipboard.writeText(text)`.
 * In WebKit (Linux, macOS), Monaco prepares for extensions of VS Code, which copy from a worker, too late after the click
 * for WebKit to allow it: `installWebKitWriteTextWorkaround` starts an empty `clipboard.write` at each click and key press
 * in an editor, and `writeText` only fills in its text. WebKit refuses many of these writes: each refusal is an error in
 * the console, and a copy that fills in a refused write reaches no clipboard.
 *
 * No extension runs here: a copy directly follows its click or key, where WebKit allows a plain write. Without the
 * prepared write, `writeText` does in WebKit what it does everywhere else. Remove this class once Monaco has an option not to
 * prepare the write, or no longer does.
 */
class PageClipboardService extends BrowserClipboardService {
  protected override installWebKitWriteTextWorkaround(): void { /* Nothing is prepared: writeText writes by itself. */ }
}

/**
 * Gives the editors this clipboard. Monaco takes the services of a page once, when it is first used: this comes after the
 * imports of its features and before any other call of it.
 */
export function installClipboardService(): void {
  StandaloneServices.initialize({ clipboardService: new SyncDescriptor(PageClipboardService) });
}
