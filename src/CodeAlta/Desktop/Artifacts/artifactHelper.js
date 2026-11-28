// The helper CodeAlta adds to every document of an artifact it shows in its window. It is served by the host, never
// stored in the artifact, and runs in the frame of the page, with the rights of the page and no more.
//
// It speaks to the window that shows the frame (bridge version 1.0): JSON-RPC 2.0 over a message port that it hands
// over with its first message. It tells the window what goes wrong in the page (an uncaught error, a rejected
// promise, what the content security policy refused, `console.error`), asks it to open a link to the web outside,
// keeps files from being dropped or pasted into the page, gives back the scroll position after a reload, and lets the
// person point at an element they comment (Comment mode). It keeps the selection of the page: the elements a type
// names with `data-alta-id`, which the person clicks and the window can set.
// A page works the same without a window that answers.
(() => {
  "use strict";
  if (window.parent === window) return;
  const bridgeVersion = "1.0";
  const channel = new MessageChannel();
  const port = channel.port1;
  const pending = new Map();
  const queued = [];
  let nextId = 1;
  let connected = false;

  const send = message => {
    if (connected) port.postMessage(message);
    else if (queued.length < 64) queued.push(message);
  };
  const notify = (method, params) => send({ jsonrpc: "2.0", method, params });
  const request = (method, params) => new Promise((resolve, reject) => {
    const id = nextId++;
    pending.set(id, { resolve, reject });
    send({ jsonrpc: "2.0", id, method, params });
  });
  const text = value => {
    try { return String(value && value.message !== undefined ? value.message : value).slice(0, 2000); }
    catch { return "(a value that cannot be shown)"; }
  };
  // The path of this document inside its artifact: its address without the token of its view.
  const path = location.pathname.replace(/^\/v\/[0-9a-f]{32}\//, "");

  const applyContext = context => {
    if (context && (context.theme === "light" || context.theme === "dark")) document.documentElement.dataset.codealtaTheme = context.theme;
  };
  // The tweaks of the artifact, as the person set them in the window: each is a custom property of the document
  // (`--tweak-<id>`), and the page is told (`codealta:tweaks`, with all the values) when one changes. A page that reads
  // `var(--tweak-accent, #2d72d2)` shows its own value where no window sets one.
  let tweaked = [];
  const applyTweaks = values => {
    if (!values || typeof values !== "object") return;
    // The values replace those before: what is no longer set is taken back, and the page shows its own.
    for (const id of tweaked) if (!Object.prototype.hasOwnProperty.call(values, id)) document.documentElement.style.removeProperty("--tweak-" + id);
    const applied = {};
    for (const id of Object.keys(values).slice(0, 64)) {
      const value = values[id];
      if (!/^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$/.test(id) || typeof value !== "string" || value.length > 500) continue;
      document.documentElement.style.setProperty("--tweak-" + id, value);
      applied[id] = value;
    }
    tweaked = Object.keys(applied);
    window.dispatchEvent(new CustomEvent("codealta:tweaks", { detail: { values: applied } }));
  };

  port.onmessage = event => {
    const message = event.data;
    if (!message || message.jsonrpc !== "2.0") return;
    if (message.id === 0 && !connected) {
      if (message.error) { port.close(); return; }
      connected = true;
      applyContext(message.result);
      applyTweaks(message.result && message.result.tweaks);
      const scroll = message.result && message.result.scroll;
      if (scroll && Number.isFinite(scroll.x) && Number.isFinite(scroll.y)) {
        const restore = () => window.scrollTo(scroll.x, scroll.y);
        if (document.readyState === "complete") restore(); else addEventListener("load", restore, { once: true });
      }
      for (const waiting of queued.splice(0)) port.postMessage(waiting);
      notify("artifact/ready", { title: document.title.slice(0, 200) });
      return;
    }
    if (message.id !== undefined && pending.has(message.id)) {
      const waiting = pending.get(message.id);
      pending.delete(message.id);
      if (message.error) waiting.reject(new Error(text(message.error))); else waiting.resolve(message.result);
      return;
    }
    if (message.method === "host/context-changed") applyContext(message.params);
    if (message.method === "host/pick-mode") pickMode(!!(message.params && message.params.on));
    if (message.method === "host/tweaks-apply") applyTweaks(message.params && message.params.values);
    if (message.method === "host/selection.set") select(message.params && message.params.ids, false);
  };

  // Comment mode: the window asks the person to point at an element. The pointer shows which one it is on, a click
  // chooses it, and Escape leaves the mode: the page gets none of this. The frame that shows the choice is the helper's.
  let picking = false, marked = null, frame = null;
  const escapeName = name => (window.CSS && CSS.escape ? CSS.escape(name) : name.replace(/[^a-zA-Z0-9_-]/g, "\\$&"));
  const alone = selector => { try { return document.querySelectorAll(selector).length === 1; } catch { return false; } };
  const stableId = id => typeof id === "string" && /^[A-Za-z][\w-]{0,63}$/.test(id) && !/\d{4,}/.test(id);
  // A selector that finds the element again after a reload: its id where it has one, else the shortest path of tags
  // from the element up that finds it alone, with the place of a step among its siblings where they are alike.
  const selectorOf = element => {
    if (stableId(element.id) && alone("#" + escapeName(element.id))) return "#" + escapeName(element.id);
    const parts = [];
    for (let node = element; node && node.nodeType === 1 && node !== document.documentElement && parts.length < 10; node = node.parentElement) {
      let part = node.localName;
      if (stableId(node.id)) part += "#" + escapeName(node.id);
      else if (node.parentElement) {
        const same = Array.from(node.parentElement.children).filter(child => child.localName === node.localName);
        if (same.length > 1) part += ":nth-of-type(" + (same.indexOf(node) + 1) + ")";
      }
      parts.unshift(part);
      if (alone(parts.join(" > "))) break;
    }
    return parts.join(" > ").slice(0, 512);
  };
  const show = element => {
    marked = element;
    if (!element) { if (frame) frame.remove(); frame = null; return; }
    if (!frame) {
      frame = document.createElement("div");
      frame.setAttribute("aria-hidden", "true");
      frame.style.cssText = "position:fixed;z-index:2147483647;pointer-events:none;box-sizing:border-box;border:2px solid #2d72d2;border-radius:3px;background:rgba(45,114,210,.14);margin:0;padding:0;";
    }
    if (!frame.isConnected) document.documentElement.append(frame);
    const box = element.getBoundingClientRect();
    frame.style.left = box.left + "px"; frame.style.top = box.top + "px"; frame.style.width = box.width + "px"; frame.style.height = box.height + "px";
  };
  const pickMode = on => {
    picking = on;
    document.documentElement.style.cursor = on ? "crosshair" : "";
    if (!on) show(null);
  };
  const pointed = event => {
    const element = event.target instanceof Element ? event.target : null;
    return element && element !== frame && element !== document.documentElement ? element : null;
  };
  const swallow = event => { if (picking) { event.preventDefault(); event.stopImmediatePropagation(); } };
  for (const type of ["pointerdown", "pointerup", "mousedown", "mouseup", "dblclick", "contextmenu", "touchstart", "touchend", "submit"]) addEventListener(type, swallow, true);
  addEventListener("pointermove", event => { if (picking) { const element = pointed(event); if (element && element !== marked) show(element); } }, true);
  addEventListener("click", event => {
    if (!picking) return;
    swallow(event);
    // The person chooses, with their pointer: a click the page makes up chooses nothing.
    const element = event.isTrusted ? pointed(event) || marked : null;
    if (!element) return;
    // The choice stays shown until the window says the mode ended.
    picking = false;
    document.documentElement.style.cursor = "";
    show(element);
    const box = element.getBoundingClientRect();
    notify("artifact/pick.selected", {
      selector: selectorOf(element), tag: element.localName,
      text: String(element.innerText || element.textContent || "").replace(/\s+/g, " ").trim().slice(0, 300),
      rect: { x: Math.round(box.left + window.scrollX), y: Math.round(box.top + window.scrollY), width: Math.round(box.width), height: Math.round(box.height) },
    });
  }, true);
  addEventListener("keydown", event => {
    if (!picking || !event.isTrusted || event.key !== "Escape") return;
    swallow(event);
    pickMode(false);
    notify("artifact/pick.cancelled", {});
  }, true);
  const follow = () => { if (marked && frame) show(marked.isConnected ? marked : null); };
  addEventListener("scroll", follow, { passive: true, capture: true });
  addEventListener("resize", follow, { passive: true });

  // The selection: the elements the markup names with `data-alta-id`. A click of the person on one selects it, a
  // click elsewhere selects nothing, and the window can set it. The elements selected carry `data-alta-selected`, and
  // the page is told (`codealta:selection`, with the ids) so that it shows them its own way.
  const selectable = id => typeof id === "string" && /^[A-Za-z0-9][A-Za-z0-9_.:-]{0,63}$/.test(id);
  let selected = [];
  const select = (ids, tell) => {
    const next = [];
    for (const id of Array.isArray(ids) ? ids.slice(0, 32) : []) if (selectable(id) && !next.includes(id)) next.push(id);
    if (next.length === selected.length && next.every((id, index) => id === selected[index])) return;
    selected = next;
    for (const element of document.querySelectorAll("[data-alta-selected]")) element.removeAttribute("data-alta-selected");
    for (const element of document.querySelectorAll("[data-alta-id]")) if (next.includes(element.getAttribute("data-alta-id"))) element.setAttribute("data-alta-selected", "");
    window.dispatchEvent(new CustomEvent("codealta:selection", { detail: { ids: next.slice() } }));
    if (tell) notify("artifact/selection.changed", { ids: next });
  };
  // (While the person points at an element to comment, the click never gets here.)
  addEventListener("click", event => {
    if (!event.isTrusted || event.button !== 0) return;
    const element = event.target instanceof Element ? event.target.closest("[data-alta-id]") : null;
    if (element) select([element.getAttribute("data-alta-id")], true);
    else if (selected.length > 0) select([], true);
  });

  // What goes wrong in the page, for the bar of its tab and for the agent that wrote it.
  addEventListener("error", event => notify("artifact/error", {
    kind: "error", message: text(event.message || event.error), source: typeof event.filename === "string" ? event.filename.replace(/^[a-z]+:\/\/[^/]+\/v\/[0-9a-f]{32}\//, "") : undefined,
    line: event.lineno || undefined, column: event.colno || undefined,
  }));
  // A script or a style sheet that does not load says so on its element only, and nothing of it reaches the window.
  addEventListener("error", event => {
    const element = event.target;
    if (!element || element === window || (element.tagName !== "SCRIPT" && element.tagName !== "LINK")) return;
    const address = String(element.src || element.href || "").replace(/^[a-z]+:\/\/[^/]+\/v\/[0-9a-f]{32}\//, "").slice(0, 300);
    notify("artifact/error", { kind: "error", message: "Not loaded: " + address });
  }, true);
  addEventListener("unhandledrejection", event => notify("artifact/error", { kind: "rejection", message: text(event.reason) }));
  addEventListener("securitypolicyviolation", event => notify("artifact/error", { kind: "policy", message: (event.violatedDirective + " " + event.blockedURI).slice(0, 2000) }));
  const consoleError = console.error;
  console.error = (...values) => {
    notify("artifact/error", { kind: "console", message: values.map(text).join(" ").slice(0, 2000) });
    consoleError.apply(console, values);
  };

  // A file is not dropped or pasted into a page: the page asks for nothing of the computer it is shown on.
  const carriesFiles = transfer => !!transfer && Array.from(transfer.types || []).includes("Files");
  addEventListener("dragover", event => { if (carriesFiles(event.dataTransfer)) { event.dataTransfer.dropEffect = "none"; event.preventDefault(); event.stopImmediatePropagation(); } }, true);
  addEventListener("drop", event => { if (carriesFiles(event.dataTransfer)) { event.preventDefault(); event.stopImmediatePropagation(); } }, true);
  addEventListener("paste", event => { if (carriesFiles(event.clipboardData)) { event.preventDefault(); event.stopImmediatePropagation(); } }, true);

  // A link to the web that the user clicks is proposed to the window, which shows where it goes and lets the user open
  // it outside; a frame goes nowhere but its artifact.
  addEventListener("click", event => {
    if (!event.isTrusted || event.defaultPrevented || event.button !== 0) return;
    const link = event.target instanceof Element ? event.target.closest("a[href]") : null;
    if (!link) return;
    let url;
    try { url = new URL(link.getAttribute("href"), location.href); } catch { return; }
    if (url.protocol !== "http:" && url.protocol !== "https:") return;
    event.preventDefault();
    request("artifact/open-link", { url: url.href }).catch(() => undefined);
  });

  // A page proposes a message for the session beside it (`codealta:send-message`, with `detail.text`) while the person
  // acts on the page: the window shows it to the person, who puts it in their prompt or not. The page is told whether
  // it was shown (`codealta:message`, with `proposed`), never whether it was sent.
  const messageProposed = proposed => window.dispatchEvent(new CustomEvent("codealta:message", { detail: { proposed } }));
  addEventListener("codealta:send-message", event => {
    const text = event && event.detail && typeof event.detail.text === "string" ? event.detail.text : "";
    // (Where the engine tells it, only while the person clicks or types in the page: a page proposes nothing by itself.)
    const acting = !navigator.userActivation || navigator.userActivation.isActive;
    if (!text.trim() || text.length > 16384 || !acting) { messageProposed(false); return; }
    request("artifact/send-message", { text }).then(result => messageProposed(!!(result && result.proposed)), () => messageProposed(false));
  });

  // Whether the keys go to a field of the page: the window then keeps its shortcuts to itself.
  const editable = element => element instanceof HTMLElement && (element.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(element.tagName));
  let typing = false;
  const tellFocus = () => {
    const now = editable(document.activeElement);
    if (now === typing) return;
    typing = now;
    notify("artifact/focus", { editable: now });
  };
  addEventListener("focusin", tellFocus);
  addEventListener("focusout", () => setTimeout(tellFocus, 0));

  // Where the page is scrolled, so that a reload after an edit shows the same place.
  let scrollTimer = 0;
  addEventListener("scroll", () => {
    if (scrollTimer) return;
    scrollTimer = setTimeout(() => { scrollTimer = 0; notify("artifact/scroll", { x: Math.round(window.scrollX), y: Math.round(window.scrollY) }); }, 250);
  }, { passive: true });

  // The document was read and ran the scripts it starts with: a page whose script never ends does not get here.
  const loaded = () => notify("artifact/loaded", {});
  if (document.readyState === "loading") addEventListener("DOMContentLoaded", loaded, { once: true }); else loaded();

  // The first message carries the port of all the others. It says nothing of the page but the path of its document.
  window.parent.postMessage({ jsonrpc: "2.0", id: 0, method: "artifact/initialize", params: { bridgeVersion, path } }, "*", [channel.port2]);
})();
