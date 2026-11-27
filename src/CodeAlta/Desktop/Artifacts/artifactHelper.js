// The helper CodeAlta adds to every document of an artifact it shows in its window. It is served by the host, never
// stored in the artifact, and runs in the frame of the page, with the rights of the page and no more.
//
// It speaks to the window that shows the frame (bridge version 1.0): JSON-RPC 2.0 over a message port that it hands
// over with its first message. It tells the window what goes wrong in the page (an uncaught error, a rejected
// promise, what the content security policy refused, `console.error`), asks it to open a link to the web outside,
// keeps files from being dropped or pasted into the page, and gives back the scroll position after a reload.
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

  port.onmessage = event => {
    const message = event.data;
    if (!message || message.jsonrpc !== "2.0") return;
    if (message.id === 0 && !connected) {
      if (message.error) { port.close(); return; }
      connected = true;
      applyContext(message.result);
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
  };

  // What goes wrong in the page, for the bar of its tab and for the agent that wrote it.
  addEventListener("error", event => notify("artifact/error", {
    kind: "error", message: text(event.message || event.error), source: typeof event.filename === "string" ? event.filename.replace(/^[a-z]+:\/\/[^/]+\/v\/[0-9a-f]{32}\//, "") : undefined,
    line: event.lineno || undefined, column: event.colno || undefined,
  }));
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

  // The first message carries the port of all the others. It says nothing of the page but the path of its document.
  window.parent.postMessage({ jsonrpc: "2.0", id: 0, method: "artifact/initialize", params: { bridgeVersion, path } }, "*", [channel.port2]);
})();
