using CodeAlta.Browser.Agent;
using CodeAlta.Browser.Toolbar;

namespace CodeAlta.Desktop.Browser.Embedded;

/// <summary>
/// The scripts of CodeAlta's two worlds in a page of the built-in browser: the agent with the input of the tools, and
/// the toolbar. They are the same on every engine.
/// </summary>
/// <remarks>
/// Input is made of DOM events with what an engine does for a real one (focus, activation, text insertion): NeoAstra
/// has no native input for a host, so a page sees <c>isTrusted === false</c>, and what a browser reserves for a real
/// gesture, such as opening a file chooser, does not react.
/// </remarks>
internal static class EmbeddedWorldScripts
{
    /// <summary>The script of the world of the agent.</summary>
    internal static string Agent { get; } = BrowserAgent.Source + "\n" + AgentCalls + "\n" + Canvas;

    /// <summary>The script of the world of the toolbar.</summary>
    internal static string Toolbar { get; } = ToolbarPrelude + "\n" + ToolbarScript.Source + "\n" + ToolbarCalls;

    // The binding the toolbar calls posts to the channel of its world, with the token of its document: an engine has no
    // execution context to name a document by.
    private static string ToolbarPrelude => $$"""
        (function () {
          if (!Object.prototype.hasOwnProperty.call(globalThis, '__codealtaToolbarDocument')) {
            // randomUUID is for secure origins only: a page of the local network is often plain http.
            Object.defineProperty(globalThis, '__codealtaToolbarDocument', { value: Array.from(crypto.getRandomValues(new Uint8Array(16)), byte => byte.toString(16).padStart(2, '0')).join('') });
          }
          globalThis.{{ToolbarScript.BindingName}} = function (payload) {
            globalThis.{{BrowserScriptWorld.ChannelName}}.postMessage(JSON.stringify({ __codealtaToolbar: globalThis.__codealtaToolbarDocument, payload: String(payload) }));
          };
        })();
        """;

    // A call of the toolbar is its name and JSON arguments, such as marked("id", 2): never evaluated as script.
    // announce says again that the toolbar of the document is ready: it said so as the document loaded, maybe before
    // anyone listened.
    private static string ToolbarCalls => $$"""
        globalThis.__codealtaWorldCalls = {
          announce() {
            if (!globalThis.__codealtaToolbar) return false;
            globalThis.{{ToolbarScript.BindingName}}(JSON.stringify({ type: 'ready', url: location.href, title: document.title }));
            return true;
          },
          toolbar({ token, call }) {
            const toolbar = globalThis.__codealtaToolbar;
            if (!toolbar || globalThis.__codealtaToolbarDocument !== token) return false;
            const parts = /^([A-Za-z_][A-Za-z0-9_]*)\(([\s\S]*)\)$/.exec(call);
            if (!parts || typeof toolbar[parts[1]] !== 'function') throw new Error('The toolbar has no such call.');
            return toolbar[parts[1]](...JSON.parse('[' + parts[2] + ']'));
          },
        };
        """;

    // Where a page paints no background, a browser paints its canvas: white, or dark under a dark color scheme. The view of
    // the built-in browser shows the background of the window of CodeAlta there instead (WebView2 takes that color as its
    // own on Windows), so a sheet of this world gives the root the color Canvas while neither the root nor the body has a
    // background of its own. It is looked at again as the document changes, with the sheet off: a page that paints its
    // body later (its styles load after the document) keeps that background on the whole canvas.
    // Removed once NeoAstra can set the background of a view.
    private const string Canvas = """
        (function () {
          if (window !== window.top || typeof CSSStyleSheet !== 'function' || !('adoptedStyleSheets' in Document.prototype)) return;
          const sheet = new CSSStyleSheet();
          sheet.replaceSync(':where(html) { background-color: Canvas; }');
          sheet.disabled = true;
          let adopted = false, pending = false;
          const clear = element => {
            if (!element) return true;
            const style = getComputedStyle(element);
            return style.backgroundColor === 'rgba(0, 0, 0, 0)' && style.backgroundImage === 'none';
          };
          const update = () => {
            pending = false;
            if (!document.documentElement) return;
            if (!adopted) { document.adoptedStyleSheets = [...document.adoptedStyleSheets, sheet]; adopted = true; }
            sheet.disabled = true;
            sheet.disabled = !(clear(document.documentElement) && clear(document.body));
          };
          const later = () => { if (!pending) { pending = true; requestAnimationFrame(update); } };
          const watch = () => {
            update();
            new MutationObserver(later).observe(document.documentElement, { attributes: true, attributeFilter: ['class', 'style'], childList: true, subtree: false });
            if (document.head) new MutationObserver(later).observe(document.head, { childList: true });
            if (document.body) new MutationObserver(later).observe(document.body, { attributes: true, attributeFilter: ['class', 'style'] });
            addEventListener('load', later, { once: true });
          };
          if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', watch, { once: true }); else watch();
        })();
        """;

    private const string AgentCalls = """
        (function () {
          const agent = () => {
            const value = globalThis.__codealtaBrowserAgent;
            if (!value) throw new Error('No snapshot found. Use take_snapshot to capture one.');
            return value;
          };
          // The element at a point, inside open shadow roots too, as the snapshot of the agent sees them.
          const at = (x, y) => {
            let element = document.elementFromPoint(x, y);
            while (element && element.shadowRoot) {
              const inner = element.shadowRoot.elementFromPoint(x, y);
              if (!inner || inner === element) break;
              element = inner;
            }
            return element || document.documentElement;
          };
          const focused = () => {
            let element = document.activeElement;
            while (element && element.shadowRoot && element.shadowRoot.activeElement) element = element.shadowRoot.activeElement;
            return element;
          };
          const held = bits => ({ altKey: !!(bits & 1), ctrlKey: !!(bits & 2), metaKey: !!(bits & 4), shiftKey: !!(bits & 8) });
          const fire = (target, kind, x, y, buttons, detail) => {
            const init = { bubbles: true, cancelable: true, composed: true, clientX: x, clientY: y, button: 0, buttons, detail };
            target.dispatchEvent(new PointerEvent('pointer' + kind, { ...init, pointerId: 1, pointerType: 'mouse', isPrimary: true, pressure: buttons ? 0.5 : 0 }));
            return target.dispatchEvent(new MouseEvent('mouse' + kind, init));
          };
          const focusable = 'a[href],area[href],button,input,select,textarea,summary,iframe,[tabindex],[contenteditable]:not([contenteditable="false"])';
          const focusOf = target => {
            const element = target.closest && target.closest(focusable);
            if (element && typeof element.focus === 'function') element.focus();
            else if (document.activeElement && document.activeElement !== document.body) document.activeElement.blur();
          };
          const insert = text => {
            if (document.execCommand('insertText', false, text)) return;
            const field = focused();
            if (!field || !('value' in field)) return;
            const [start, end] = [field.selectionStart ?? field.value.length, field.selectionEnd ?? field.value.length];
            const setter = Object.getOwnPropertyDescriptor(Object.getPrototypeOf(field), 'value')?.set;
            const value = field.value.slice(0, start) + text + field.value.slice(end);
            if (setter) setter.call(field, value); else field.value = value;
            field.setSelectionRange?.(start + text.length, start + text.length);
            field.dispatchEvent(new InputEvent('input', { bubbles: true, composed: true, inputType: 'insertText', data: text }));
          };
          const tab = back => {
            const all = [...document.querySelectorAll(focusable)].filter(element => element.tabIndex >= 0 && !element.disabled && element.getClientRects().length);
            if (!all.length) return;
            const index = all.indexOf(focused());
            all[(index + (back ? -1 : 1) + all.length + (index < 0 && back ? 1 : 0)) % all.length].focus();
          };
          // The caret keys: an input moves its own selection; other text moves the selection of the document.
          const move = (name, extend, target) => {
            const steps = { ArrowLeft: ['backward', 'character'], ArrowRight: ['forward', 'character'], ArrowUp: ['backward', 'line'], ArrowDown: ['forward', 'line'], Home: ['backward', 'lineboundary'], End: ['forward', 'lineboundary'] };
            const step = steps[name];
            if (!step) return false;
            const text = target && typeof target.setSelectionRange === 'function' && typeof target.value === 'string' && (target.localName === 'textarea' || /^(text|search|url|tel|password|email)?$/.test(target.type || ''));
            if (text && !(target.localName === 'textarea' && step[1] === 'line')) {
              const length = target.value.length;
              const anchor = target.selectionDirection === 'backward' ? target.selectionEnd : target.selectionStart;
              let caret = target.selectionDirection === 'backward' ? target.selectionStart : target.selectionEnd;
              if (step[1] === 'lineboundary') {
                caret = step[0] === 'backward' ? target.value.lastIndexOf('\n', caret - 1) + 1 : (target.value.indexOf('\n', caret) + 1 || length + 1) - 1;
              } else if (!extend && target.selectionStart !== target.selectionEnd) {
                caret = step[0] === 'backward' ? target.selectionStart : target.selectionEnd;
              } else {
                caret = Math.max(0, Math.min(length, caret + (step[0] === 'backward' ? -1 : 1)));
              }
              if (extend) target.setSelectionRange(Math.min(anchor, caret), Math.max(anchor, caret), caret < anchor ? 'backward' : 'forward');
              else target.setSelectionRange(caret, caret);
              return true;
            }
            const selection = getSelection();
            if (selection && typeof selection.modify === 'function') selection.modify(extend ? 'extend' : 'move', step[0], step[1]);
            return true;
          };
          const act = (key, bits, target) => {
            const command = (bits & 6) !== 0;
            if (command && key.key.toLowerCase() === 'a') document.execCommand('selectAll');
            else if (command) return;
            else if (key.key === 'Tab') tab((bits & 8) !== 0);
            else if (move(key.key, (bits & 8) !== 0, target)) return;
            else if (key.key === 'Backspace') document.execCommand('delete');
            else if (key.key === 'Delete') document.execCommand('forwardDelete');
            else if (key.key === 'Enter') {
              if (target.localName === 'textarea' || target.isContentEditable) document.execCommand('insertLineBreak');
              else if (target.localName === 'input' && target.form) target.form.requestSubmit();
              else if (target.localName === 'a' || target.localName === 'button' || target.localName === 'summary') target.click();
            }
            else if (key.key === ' ' && (target.localName === 'button' || target.localName === 'summary' || (target.localName === 'input' && /^(checkbox|radio|button|submit)$/.test(target.type)))) target.click();
            else if (key.text) insert(key.text);
          };
          globalThis.__codealtaWorldCalls = {
            call: ({ operation, options }) => {
              const value = globalThis.__codealtaBrowserAgent;
              return value ? value.call(operation, options) : 'codealta-agent-missing';
            },
            // An element can be several arguments: its marker holds one token for each.
            mark: ({ uid, token }) => {
              const element = agent().element(uid);
              element.setAttribute('data-codealta-argument', ((element.getAttribute('data-codealta-argument') || '') + ' ' + token).trim());
              return true;
            },
            move: ({ x, y }) => { fire(at(x, y), 'move', x, y, 0, 0); return true; },
            click: ({ x, y, count }) => {
              const target = at(x, y);
              fire(target, 'move', x, y, 0, 0);
              for (let detail = 1; detail <= Math.max(count, 1); detail++) {
                if (fire(target, 'down', x, y, 1, detail)) focusOf(target);
                fire(target, 'up', x, y, 0, detail);
                target.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, composed: true, clientX: x, clientY: y, button: 0, detail }));
              }
              if (count > 1) target.dispatchEvent(new MouseEvent('dblclick', { bubbles: true, cancelable: true, composed: true, clientX: x, clientY: y, button: 0, detail: 2 }));
              return true;
            },
            drag: ({ fromX, fromY, toX, toY }) => {
              const source = at(fromX, fromY);
              fire(source, 'move', fromX, fromY, 0, 0);
              fire(source, 'down', fromX, fromY, 1, 1);
              const steps = 8;
              for (let step = 1; step <= steps; step++) {
                const [x, y] = [fromX + (toX - fromX) * step / steps, fromY + (toY - fromY) * step / steps];
                fire(at(x, y), 'move', x, y, 1, 0);
              }
              fire(at(toX, toY), 'up', toX, toY, 0, 1);
              return true;
            },
            key: ({ key, down, modifiers }) => {
              const target = focused() || document.body || document.documentElement;
              const init = { key: key.key, code: key.code, bubbles: true, cancelable: true, composed: true, ...held(modifiers) };
              const allowed = target.dispatchEvent(new KeyboardEvent(down ? 'keydown' : 'keyup', init));
              if (!down || !allowed) return true;
              if (key.text && (modifiers & 6) === 0) target.dispatchEvent(new KeyboardEvent('keypress', init));
              act(key, modifiers, target);
              return true;
            },
            text: ({ text }) => { insert(text); return true; },
          };
        })();
        """;
}
