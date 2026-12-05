// The helper CodeAlta adds to every document of an artifact it shows in its window. It is served by the host, never
// stored in the artifact, and runs in the frame of the page, with the rights of the page and no more.
//
// It speaks to the window that shows the frame (bridge version 1.0): JSON-RPC 2.0 over a message port that it hands
// over with its first message. It tells the window what goes wrong in the page (an uncaught error, a rejected
// promise, what the content security policy refused, `console.error`), asks it to open a link to the web outside,
// keeps files from being dropped or pasted into the page, gives back the scroll position after a reload, and lets the
// person point at an element they comment (Comment mode) and marks the elements the open comments are about. It keeps the selection of the page: the elements a type
// names with `data-alta-id`, which the person clicks and the window can set. It gives the page the values of its
// tweaks, and tells the window the controls a page declares itself and the values the person sets in the page.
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

  // (What a page says before the window answers waits, up to a number of messages; what says that the document is
  // there always waits, whatever the page said before it.)
  const send = (message, always) => {
    if (connected) port.postMessage(message);
    else if (always || queued.length < 64) queued.push(message);
  };
  const notify = (method, params, always) => send({ jsonrpc: "2.0", method, params }, always);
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
    // As many as a manifest declares and a page declares itself (64 and 32).
    const applied = {};
    let count = 0;
    for (const id of Object.keys(values)) {
      const value = values[id];
      if (count >= 96 || !/^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$/.test(id) || typeof value !== "string" || value.length > 500) continue;
      applied[id] = value;
      count++;
    }
    // The values replace those before: what is no longer set is taken back, and the page shows its own.
    for (const id of tweaked) if (!Object.prototype.hasOwnProperty.call(applied, id)) document.documentElement.style.removeProperty("--tweak-" + id);
    for (const id of Object.keys(applied)) document.documentElement.style.setProperty("--tweak-" + id, applied[id]);
    tweaked = Object.keys(applied);
    window.dispatchEvent(new CustomEvent("codealta:tweaks", { detail: { values: applied } }));
  };

  // A page declares controls of its own while it runs (`codealta:tweaks-register`, with `detail.tweaks`: all of them,
  // each as a manifest writes one), and says the values the person set with a control of the page itself
  // (`codealta:tweaks-change`, with `detail.values` by id). The window shows the controls beside the page, checks each
  // value against its control, and gives the page what it keeps (`codealta:tweaks`).
  const plain = value => { try { return JSON.parse(JSON.stringify(value)); } catch { return null; } };
  addEventListener("codealta:tweaks-register", event => {
    const tweaks = plain(event && event.detail && event.detail.tweaks);
    notify("artifact/tweaks.register", { tweaks: Array.isArray(tweaks) ? tweaks.slice(0, 128) : [] });
  });
  addEventListener("codealta:tweaks-change", event => {
    const values = plain(event && event.detail && event.detail.values);
    if (values && typeof values === "object" && !Array.isArray(values)) notify("artifact/tweaks.changed", { values });
  });

  port.onmessage = event => {
    const message = event.data;
    if (!message || message.jsonrpc !== "2.0") return;
    if (message.id === 0 && !connected) {
      if (message.error) { port.close(); return; }
      connected = true;
      // What the page said while it was loading goes first: what it says when it is told its values comes after.
      for (const waiting of queued.splice(0)) port.postMessage(waiting);
      applyContext(message.result);
      applyTweaks(message.result && message.result.tweaks);
      const scroll = message.result && message.result.scroll;
      if (scroll && Number.isFinite(scroll.x) && Number.isFinite(scroll.y)) {
        const restore = () => window.scrollTo(scroll.x, scroll.y);
        if (document.readyState === "complete") restore(); else addEventListener("load", restore, { once: true });
      }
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
    if (message.method === "host/threads-mark") markThreads(message.params && message.params.marks);
    if (message.method === "host/preview-patch") applyPreviewPatch(message.params);
    if (message.method === "host/agent-presence") showAgentPresence(message.params);
  };

  // Bounded 60fps live preview patches from the Blueprint Inspector (0 disk writes).
  const previewedVars = new Map();
  const previewedNodes = new Map();
  let previewedModeBefore = undefined;
  const safeCssProp = /^--[A-Za-z0-9][A-Za-z0-9_-]{0,80}$/;
  const safeStyleProps = new Set(["color", "backgroundColor", "borderColor", "fontSize", "fontWeight", "lineHeight", "letterSpacing", "borderRadius", "padding", "margin", "opacity", "width", "height"]);
  const clearPreviewPatch = () => {
    const rootStyle = document.documentElement.style;
    for (const [prop, prev] of previewedVars) {
      if (prev) rootStyle.setProperty(prop, prev); else rootStyle.removeProperty(prop);
    }
    previewedVars.clear();
    if (previewedModeBefore !== undefined) {
      if (previewedModeBefore === null) delete document.documentElement.dataset.dsMode;
      else document.documentElement.dataset.dsMode = previewedModeBefore;
      previewedModeBefore = undefined;
    }
    for (const [el, prevMap] of previewedNodes) {
      if (!el.isConnected) continue;
      for (const [prop, prev] of prevMap) el.style[prop] = prev;
    }
    previewedNodes.clear();
    window.dispatchEvent(new CustomEvent("codealta:preview-patch", { detail: { clear: true } }));
  };
  const applyPreviewPatch = params => {
    if (!params || typeof params !== "object") return;
    if (params.clear) { clearPreviewPatch(); return; }
    const rootStyle = document.documentElement.style;
    if (params.cssVars && typeof params.cssVars === "object") {
      let count = 0;
      for (const prop of Object.keys(params.cssVars)) {
        if (count >= 128 || !safeCssProp.test(prop)) continue;
        const val = params.cssVars[prop];
        if (val !== null && (typeof val !== "string" || val.length > 500 || /[\r\n;{}]/.test(val))) continue;
        if (!previewedVars.has(prop)) previewedVars.set(prop, rootStyle.getPropertyValue(prop));
        if (val === null) rootStyle.removeProperty(prop); else rootStyle.setProperty(prop, val);
        count++;
      }
    }
    if (typeof params.mode === "string" && /^[a-z0-9-]{1,32}$/.test(params.mode)) {
      if (previewedModeBefore === undefined) previewedModeBefore = document.documentElement.dataset.dsMode ?? null;
      document.documentElement.dataset.dsMode = params.mode;
    }
    if (params.nodeStyles && typeof params.nodeStyles === "object") {
      let nodeCount = 0;
      for (const id of Object.keys(params.nodeStyles)) {
        if (nodeCount >= 32 || !selectable(id)) continue;
        const styles = params.nodeStyles[id];
        if (!styles || typeof styles !== "object") continue;
        const el = document.querySelector(`[data-alta-id="${escapeName(id)}"]`);
        if (!el || !(el instanceof HTMLElement)) continue;
        let saved = previewedNodes.get(el);
        if (!saved) { saved = new Map(); previewedNodes.set(el, saved); }
        for (const key of Object.keys(styles)) {
          if (!safeStyleProps.has(key)) continue;
          const v = styles[key];
          if (typeof v !== "string" || v.length > 200 || /[\r\n;{}]/.test(v)) continue;
          if (!saved.has(key)) saved.set(key, el.style[key] || "");
          el.style[key] = v;
        }
        nodeCount++;
      }
    }
    if (params.frameRects && typeof params.frameRects === "object") {
      let rectCount = 0;
      for (const id of Object.keys(params.frameRects)) {
        if (rectCount >= 32 || !selectable(id)) continue;
        const rect = params.frameRects[id];
        if (!rect || typeof rect !== "object") continue;
        const el = document.querySelector(`[data-alta-id="${escapeName(id)}"]`);
        if (!el || !(el instanceof HTMLElement)) continue;
        let saved = previewedNodes.get(el);
        if (!saved) { saved = new Map(); previewedNodes.set(el, saved); }
        const setProp = (prop, val) => {
          if (!saved.has(prop)) saved.set(prop, el.style[prop] || "");
          el.style[prop] = val;
        };
        if (typeof rect.x === "number" && Number.isFinite(rect.x)) setProp("left", `${rect.x}px`);
        if (typeof rect.y === "number" && Number.isFinite(rect.y)) setProp("top", `${rect.y}px`);
        if (typeof rect.width === "number" && Number.isFinite(rect.width) && rect.width > 0) setProp("width", `${rect.width}px`);
        if (typeof rect.height === "number" && Number.isFinite(rect.height) && rect.height > 0) setProp("height", `${rect.height}px`);
        if (typeof rect.layer === "number" && Number.isFinite(rect.layer)) setProp("zIndex", String(Math.round(rect.layer)));
        if (typeof rect.rotation === "number" && Number.isFinite(rect.rotation)) setProp("transform", Math.abs(rect.rotation) > 0.01 ? `rotate(${rect.rotation}deg)` : "");
        rectCount++;
      }
    }
    window.dispatchEvent(new CustomEvent("codealta:preview-patch", { detail: { cssVars: params.cssVars || null, mode: params.mode || null } }));
  };

  // Subtle agent-activity overlay pill/ring in the isolated Shadow DOM layer while an AI session edits the artifact.
  let presenceEl = null;
  const showAgentPresence = params => {
    if (!params || !params.active) {
      if (presenceEl) { presenceEl.remove(); presenceEl = null; tidy(); }
      return;
    }
    const root = layer();
    if (!root) return;
    if (!presenceEl) {
      presenceEl = document.createElement("div");
      presenceEl.style.cssText = "position:fixed;right:12px;bottom:12px;z-index:2;pointer-events:none;padding:4px 10px;border-radius:999px;background:rgba(45,114,210,0.92);color:#fff;font:600 11px/1.4 system-ui,sans-serif;box-shadow:0 4px 12px rgba(0,0,0,0.22);";
      root.append(presenceEl);
    }
    const label = typeof params.label === "string" && params.label.trim() ? params.label.trim().slice(0, 64) : "AI editing";
    const status = typeof params.status === "string" && params.status.trim() ? ` · ${params.status.trim().slice(0, 48)}` : "";
    presenceEl.textContent = label + status;
  };

  // What the helper draws over the page (the frame around what the person points at, the marks of the comments) is
  // kept in a shadow tree of an element of its own: no selector of the page finds it, and the ordinary styles of the
  // page do not reach it (a script of the page still does: it is the page's document). The element is there only
  // while something is drawn. A page that made that element its own has nothing drawn over it.
  let overlay = null;
  const layer = () => {
    if (!overlay) {
      try {
        const element = document.createElement("codealta-overlay");
        element.setAttribute("aria-hidden", "true");
        element.style.cssText = "all:initial !important;position:fixed !important;left:0 !important;top:0 !important;width:0 !important;height:0 !important;"
          + "z-index:2147483647 !important;pointer-events:none !important;display:block !important;visibility:visible !important;opacity:1 !important;"
          + "transform:none !important;filter:none !important;";
        overlay = { element, root: element.attachShadow({ mode: "open" }) };
      } catch { return null; }
    }
    if (!overlay.element.isConnected) document.documentElement.append(overlay.element);
    return overlay.root;
  };
  const tidy = () => { if (overlay && overlay.root.childElementCount === 0) overlay.element.remove(); };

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
  // Draws the frame at a box of the window of the page; nothing takes it away.
  const showBox = box => {
    if (!box) { if (frame) frame.remove(); frame = null; tidy(); return; }
    const root = layer();
    if (!root) return;
    if (!frame) {
      frame = document.createElement("div");
      // (Above the marks of the comments, which are drawn again while the person points.)
      frame.style.cssText = "position:fixed;z-index:1;pointer-events:none;box-sizing:border-box;border:2px solid #2d72d2;border-radius:3px;background:rgba(45,114,210,.14);margin:0;padding:0;";
    }
    if (!frame.isConnected) root.append(frame);
    frame.style.left = box.left + "px"; frame.style.top = box.top + "px"; frame.style.width = box.width + "px"; frame.style.height = box.height + "px";
  };
  const show = element => {
    marked = element;
    showBox(element ? element.getBoundingClientRect() : null);
  };
  // The person points with one press: where they let go without having drawn chooses the element under the pointer,
  // and a press that draws chooses an area. `from` is where they pressed and `area` the rectangle they draw, both in
  // the page, so that a scroll while they draw moves neither; `drawn` is the area they chose. One pointer is followed,
  // the one that pressed while the window asked: once it draws, wherever it goes (`pressed`), also outside the frame.
  // Another pointer, a press that started before the window asked, a click the keyboard makes, and what the page
  // makes up, choose nothing.
  let from = null, area = null, drawn = null, pressed = null, clickedMark = null;
  // A press is the page's or the helper's from its start to its end. One whose start the helper kept from the page
  // (`kept`: it started while the person pointed) is not the page's when it ends either, also after the mode ended:
  // what ends it (the release, mouseup, touchend, the click) is eaten until the browser is done with it (`eating`).
  // One the page heard start (`pages`: it started before the person pointed) ends for the page, also while the
  // person points (`passing`): a page that follows a drag is told that it ended.
  const kept = new Set(), pages = new Set();
  let eating = false, passing = false;
  const ending = new Set(["pointerup", "mouseup", "touchend", "click"]);
  const eat = () => { eating = true; setTimeout(() => { eating = false; }, 0); };
  const pass = () => { passing = true; setTimeout(() => { passing = false; }, 0); };
  const rectTo = (x, y) => ({ x: Math.min(from.x, x), y: Math.min(from.y, y), width: Math.abs(x - from.x), height: Math.abs(y - from.y) });
  const showArea = rect => { marked = null; showBox({ left: rect.x - window.scrollX, top: rect.y - window.scrollY, width: rect.width, height: rect.height }); };
  const endPress = () => {
    if (pressed !== null) { try { document.documentElement.releasePointerCapture(pressed); } catch { /* It was let go already. */ } }
    from = area = pressed = null;
  };
  // While the person points, the pointer says so, and a finger draws an area: it does not scroll the page. What the
  // page had for both comes back as soon as they chose, or the window ended the mode.
  // (An end of the mode while nobody points changes nothing of the page.)
  const lent = ["cursor", "touch-action"];
  let before = null;
  const startPointing = () => {
    picking = true;
    const style = document.documentElement.style;
    before ??= lent.map(name => [name, style.getPropertyValue(name), style.getPropertyPriority(name)]);
    style.setProperty("cursor", "crosshair");
    style.setProperty("touch-action", "none");
  };
  const endPointing = () => {
    picking = false;
    if (before === null) return;
    for (const [name, value, priority] of before) document.documentElement.style.setProperty(name, value, priority);
    before = null;
  };
  const pickMode = on => {
    // (A press that is still down when the mode ends or starts again chooses nothing: its release is still not the page's.)
    endPress();
    drawn = null;
    show(null);
    if (on) startPointing(); else endPointing();
  };
  const pointed = event => {
    const element = event.target instanceof Element ? event.target : null;
    return element && element !== document.documentElement && (!overlay || element !== overlay.element) ? element : null;
  };
  const under = (x, y) => {
    const element = document.elementFromPoint(x, y);
    return element && element !== document.documentElement && (!overlay || element !== overlay.element) ? element : null;
  };
  const markFromEvent = event => {
    if (threadMarks.length === 0 || typeof event.composedPath !== "function") return null;
    const pathNodes = event.composedPath();
    for (const node of pathNodes) {
      for (const mark of threadMarks) if (mark.badge === node) return mark;
    }
    return null;
  };
  const taken = event => { event.preventDefault(); event.stopImmediatePropagation(); };
  // (What the page makes up after the mode ended is the page's: only what the browser tells of a press is eaten.)
  const swallow = event => {
    if (clickedMark && event.isTrusted) { taken(event); return; }
    if (passing && ending.has(event.type)) return;
    if (picking || (eating && event.isTrusted && ending.has(event.type))) taken(event);
  };
  // (These two before what keeps the press from the page, which ends the hearing of it.)
  addEventListener("pointerdown", event => {
    if (!event.isTrusted) return;
    const hitMark = event.button === 0 && event.isPrimary ? markFromEvent(event) : null;
    if (hitMark) {
      clickedMark = { mark: hitMark, pointer: event.pointerId };
      taken(event);
      eat();
      return;
    }
    // (A pointer that presses again: the end of its press before was not heard, and is awaited no more. Nor are
    // presses without end remembered.)
    kept.delete(event.pointerId); pages.delete(event.pointerId);
    if (kept.size + pages.size > 32) { kept.clear(); pages.clear(); }
    (picking ? kept : pages).add(event.pointerId);
    if (!picking || event.button !== 0 || !event.isPrimary || from) return;
    from = { x: event.clientX + window.scrollX, y: event.clientY + window.scrollY, pointer: event.pointerId };
  }, true);
  addEventListener("pointerup", event => {
    if (!event.isTrusted) return;
    if (clickedMark && event.pointerId === clickedMark.pointer) {
      const hit = clickedMark.mark;
      clickedMark = null;
      taken(event);
      eat();
      const box = hit.box.getBoundingClientRect();
      notify("artifact/thread.clicked", {
        selector: hit.selector || "",
        rect: hit.rect || null,
        seen: { x: Math.round(box.left), y: Math.round(box.top), width: Math.round(box.width), height: Math.round(box.height) },
      });
      return;
    }
    if (pages.delete(event.pointerId)) { if (picking) pass(); return; }
    const mine = kept.delete(event.pointerId);
    if (!picking || !from || event.pointerId !== from.pointer) {
      // (While the person points, every other release is eaten as all the page would hear is.)
      if (mine && !picking) { taken(event); eat(); }
      return;
    }
    // Where the pointer is let go ends the area, whatever its last move was (the page may have scrolled since).
    const chosen = area ? rectTo(event.clientX + window.scrollX, event.clientY + window.scrollY) : null;
    endPress();
    taken(event);
    eat();
    if (chosen && (chosen.width > 6 || chosen.height > 6)) {
      // The area stays shown until the window says the mode ended.
      endPointing();
      drawn = { x: Math.round(chosen.x), y: Math.round(chosen.y), width: Math.round(chosen.width), height: Math.round(chosen.height) };
      showArea(drawn);
      // (`seen` is where it is in the frame now, for the window that takes a picture of it.)
      notify("artifact/pick.selected", { selector: "", tag: "", text: "", rect: drawn, seen: { x: drawn.x - window.scrollX, y: drawn.y - window.scrollY, width: drawn.width, height: drawn.height } });
      return;
    }
    // A press that drew nothing larger than a click chooses the element under the pointer. Over nothing of the page,
    // it chooses nothing, and the person points again.
    const element = under(event.clientX, event.clientY);
    show(element);
    if (!element) return;
    // The choice stays shown until the window says the mode ended.
    endPointing();
    const box = element.getBoundingClientRect();
    notify("artifact/pick.selected", {
      selector: selectorOf(element), tag: element.localName,
      text: String(element.innerText || element.textContent || "").replace(/\s+/g, " ").trim().slice(0, 300),
      rect: { x: Math.round(box.left + window.scrollX), y: Math.round(box.top + window.scrollY), width: Math.round(box.width), height: Math.round(box.height) },
      seen: { x: Math.round(box.left), y: Math.round(box.top), width: Math.round(box.width), height: Math.round(box.height) },
    });
  }, true);
  const giveUp = () => { clickedMark = null; if (!from) return; const drawing = !!area; endPress(); if (drawing && picking) show(null); };
  addEventListener("pointercancel", event => {
    if (!event.isTrusted) return;
    if (clickedMark && event.pointerId === clickedMark.pointer) clickedMark = null;
    kept.delete(event.pointerId); pages.delete(event.pointerId);
    if (from && event.pointerId === from.pointer) giveUp();
  }, true);
  addEventListener("blur", giveUp);
  // (A click while the person points is theirs or the keyboard's: it chooses nothing, and is not the page's.)
  for (const type of ["pointerdown", "pointerup", "mousedown", "mouseup", "click", "dblclick", "contextmenu", "touchstart", "touchend", "submit"]) addEventListener(type, swallow, { capture: true, passive: false });
  // (The moves of the press that points are not the page's, in whichever words the browser tells them: a page that
  // draws under the pointer or the finger draws nothing.)
  for (const type of ["mousemove", "touchmove"]) addEventListener(type, event => { if (picking && from && event.isTrusted) event.stopImmediatePropagation(); }, true);
  addEventListener("pointermove", event => {
    if (!picking || !event.isTrusted) return;
    if (from) {
      // (Another pointer changes nothing of the one that is followed.)
      if (event.pointerId !== from.pointer) return;
      if (event.buttons & 1) {
        event.stopImmediatePropagation();
        const next = rectTo(event.clientX + window.scrollX, event.clientY + window.scrollY);
        if (!area && next.width <= 6 && next.height <= 6) return;
        if (!area) {
          pressed = from.pointer;
          try { document.documentElement.setPointerCapture(pressed); } catch { pressed = null; }
        }
        area = next;
        showArea(area);
        return;
      }
      // (A press that ended where the page does not hear it drew nothing.)
      giveUp();
    }
    const element = pointed(event);
    if (element && element !== marked) show(element);
  }, true);
  addEventListener("keydown", event => {
    if (!picking || !event.isTrusted || event.key !== "Escape") return;
    swallow(event);
    pickMode(false);
    notify("artifact/pick.cancelled", {});
  }, true);
  // The elements and the areas the open threads of the review are about, while the person comments: a dashed frame
  // around each, with how many threads it has. The frames are the helper's, take no pointer, and follow what they mark.
  let threadMarks = [], threadTimer = 0;
  const placeThreadMarks = () => {
    for (const mark of threadMarks) {
      let box = null;
      if (mark.rect) box = { left: mark.rect.x - window.scrollX, top: mark.rect.y - window.scrollY, width: mark.rect.width, height: mark.rect.height };
      else {
        try { const element = document.querySelector(mark.selector); box = element && element.getBoundingClientRect(); } catch { box = null; }
        // (An element the page does not draw has no place to mark.)
        if (box && box.width === 0 && box.height === 0) box = null;
      }
      if (!box) { mark.box.style.display = "none"; continue; }
      mark.box.style.display = "";
      mark.box.style.left = box.left + "px"; mark.box.style.top = box.top + "px"; mark.box.style.width = box.width + "px"; mark.box.style.height = box.height + "px";
    }
  };
  const markThreads = marks => {
    for (const mark of threadMarks) mark.box.remove();
    threadMarks = [];
    for (const mark of Array.isArray(marks) ? marks.slice(0, 64) : []) {
      if (!mark) continue;
      const rect = mark.rect && [mark.rect.x, mark.rect.y, mark.rect.width, mark.rect.height].every(Number.isFinite) ? mark.rect : null;
      if (!rect && (typeof mark.selector !== "string" || mark.selector.length > 512)) continue;
      const box = document.createElement("div");
      box.className = "mark";
      box.style.cssText = "position:fixed;z-index:0;pointer-events:none;box-sizing:border-box;border:2px dashed #2d72d2;border-radius:4px;background:rgba(45,114,210,.06);margin:0;padding:0;";
      const count = document.createElement("span");
      count.textContent = String(Number.isInteger(mark.count) && mark.count > 0 ? Math.min(mark.count, 99) : 1);
      count.title = "View comment thread";
      count.style.cssText = "position:absolute;top:-9px;right:4px;min-width:22px;height:22px;box-sizing:border-box;padding:0 6px;border-radius:11px 11px 11px 3px;background:#2d72d2;color:#fff;border:2px solid #fff;box-shadow:0 2px 6px rgba(0,0,0,.28);font:600 11px/18px system-ui,sans-serif;text-align:center;pointer-events:auto;cursor:pointer;";
      box.append(count);
      const root = layer();
      if (!root) break;
      root.append(box);
      threadMarks.push({ selector: rect ? null : mark.selector, rect, box, badge: count });
    }
    placeThreadMarks();
    // (A page draws again without scrolling: the frames are put back on their elements now and then.)
    if (threadMarks.length > 0 && !threadTimer) threadTimer = setInterval(placeThreadMarks, 500);
    if (threadMarks.length === 0 && threadTimer) { clearInterval(threadTimer); threadTimer = 0; }
    tidy();
  };
  const follow = () => {
    if (marked && frame) show(marked.isConnected ? marked : null);
    else if (area && frame) showArea(area);
    else if (drawn && frame) showArea(drawn);
    placeThreadMarks();
    placeSelectionMarks();
  };
  addEventListener("scroll", follow, { passive: true, capture: true });
  addEventListener("resize", follow, { passive: true });

  // The selection: the elements the markup names with `data-alta-id`. A click of the person on one selects it, a
  // click elsewhere selects nothing, and the window can set it. The elements selected carry `data-alta-selected`,
  // a crisp visual selection box is drawn in the helper overlay (never clipped by overflow or display:contents), and
  // the page is told (`codealta:selection`, with the ids) so that it shows them its own way.
  const selectable = id => typeof id === "string" && /^[A-Za-z0-9][A-Za-z0-9_.:-]{0,63}$/.test(id);
  let selected = [];
  const selectionBoxes = [];
  const elementBounds = element => {
    const rect = element.getBoundingClientRect();
    if (rect.width >= 1 && rect.height >= 1) return rect;
    // Containers with `display: contents` have an empty rect: compute the union rect of visible descendants.
    let minL = Infinity, minT = Infinity, maxR = -Infinity, maxB = -Infinity;
    for (const child of element.children) {
      const r = child.getBoundingClientRect();
      if (r.width < 1 && r.height < 1) continue;
      if (r.left < minL) minL = r.left;
      if (r.top < minT) minT = r.top;
      if (r.right > maxR) maxR = r.right;
      if (r.bottom > maxB) maxB = r.bottom;
    }
    if (!Number.isFinite(minL)) return null;
    return { left: minL, top: minT, width: maxR - minL, height: maxB - minT };
  };
  const clearSelectionMarks = () => {
    while (selectionBoxes.length > 0) selectionBoxes.pop().box.remove();
    tidy();
  };
  const placeSelectionMarks = () => {
    for (const entry of selectionBoxes) {
      if (!entry.element.isConnected) { entry.box.style.display = "none"; continue; }
      const rect = elementBounds(entry.element);
      if (!rect || rect.width < 1 || rect.height < 1) { entry.box.style.display = "none"; continue; }
      entry.box.style.display = "block";
      entry.box.style.left = (rect.left - 2) + "px";
      entry.box.style.top = (rect.top - 2) + "px";
      entry.box.style.width = (rect.width + 4) + "px";
      entry.box.style.height = (rect.height + 4) + "px";
    }
  };
  const drawSelectionMarks = () => {
    clearSelectionMarks();
    if (selected.length === 0) return;
    const root = layer();
    if (!root) return;
    for (const element of document.querySelectorAll("[data-alta-selected]")) {
      const id = element.getAttribute("data-alta-id") || "";
      const box = document.createElement("div");
      box.style.cssText = "position:fixed;z-index:0;pointer-events:none;box-sizing:border-box;border:2px solid #38bdf8;border-radius:4px;background:rgba(56,189,248,0.08);box-shadow:0 0 0 1px rgba(15,23,42,0.45);margin:0;padding:0;";
      if (id) {
        const tag = document.createElement("span");
        tag.textContent = id;
        tag.style.cssText = "position:absolute;left:-2px;top:-20px;padding:1px 6px;border-radius:3px 3px 3px 0;background:#0284c7;color:#ffffff;font:600 10px/16px system-ui,-apple-system,sans-serif;white-space:nowrap;letter-spacing:0.01em;box-shadow:0 1px 3px rgba(0,0,0,0.35);";
        box.append(tag);
      }
      root.append(box);
      selectionBoxes.push({ element, box });
    }
    placeSelectionMarks();
  };
  const select = (ids, tell) => {
    const next = [];
    for (const id of Array.isArray(ids) ? ids.slice(0, 32) : []) if (selectable(id) && !next.includes(id)) next.push(id);
    if (next.length === selected.length && next.every((id, index) => id === selected[index])) {
      placeSelectionMarks();
      return;
    }
    selected = next;
    for (const element of document.querySelectorAll("[data-alta-selected]")) element.removeAttribute("data-alta-selected");
    for (const element of document.querySelectorAll("[data-alta-id]")) if (next.includes(element.getAttribute("data-alta-id"))) element.setAttribute("data-alta-selected", "");
    drawSelectionMarks();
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

  // A page asks the plugin its artifact carries (`codealta:invoke`, with `detail.handler`, `detail.input` as JSON and
  // an `id` of the page's own): what needs a computer is done there, once the artifact is trusted. The page is
  // answered with `codealta:invoked`: `detail.id`, `detail.handler`, `detail.ok`, then `detail.result` or
  // `detail.error` (`untrusted`, `unknown`, `busy`, `too_large`, `invalid`, `failed`).
  addEventListener("codealta:invoke", event => {
    const detail = event && event.detail;
    if (!detail || typeof detail.handler !== "string") return;
    const id = detail.id, handler = detail.handler;
    const invoked = answer => window.dispatchEvent(new CustomEvent("codealta:invoked", { detail: Object.assign({ id, handler }, answer) }));
    let input;
    // (What is sent is data: a value that is not JSON is not sent, and is no call.)
    try { input = detail.input === undefined ? null : JSON.parse(JSON.stringify(detail.input)); }
    catch { invoked({ ok: false, error: "invalid" }); return; }
    request("artifact/plugin.invoke", { handler, input }).then(
      result => invoked(result && result.ok ? { ok: true, result: result.result } : { ok: false, error: String((result && result.error) || "failed") }),
      () => invoked({ ok: false, error: "failed" }));
  });

  // A page asks to save a file it made (`codealta:download`, with `detail.name`, then `detail.text` or the bytes as
  // `detail.base64`, and an `id` of the page's own), while the person acts on the page: the person says where in the
  // dialog of the system, or closes it. Only an artifact whose manifest asks for it (`capabilities.downloads`) and that
  // is trusted saves a file. The page is answered with `codealta:downloaded`: `detail.id`, `detail.saved`, and
  // `detail.error` when it was not (`untrusted`, `cancelled`, `busy`, `invalid`, `unavailable`, `failed`).
  addEventListener("codealta:download", event => {
    const detail = event && event.detail;
    if (!detail || typeof detail.name !== "string") return;
    const id = detail.id;
    const downloaded = error => window.dispatchEvent(new CustomEvent("codealta:downloaded", { detail: error ? { id, saved: false, error } : { id, saved: true } }));
    const content = typeof detail.base64 === "string" ? { base64: detail.base64 } : typeof detail.text === "string" ? { text: detail.text } : null;
    // (Where the engine tells it, only while the person clicks or types in the page: a page opens no dialog by itself.)
    const acting = !navigator.userActivation || navigator.userActivation.isActive;
    if (!content || !acting) { downloaded("invalid"); return; }
    request("artifact/download", Object.assign({ name: detail.name }, content)).then(
      result => downloaded(result && result.saved ? null : String((result && result.error) || "failed")), () => downloaded("failed"));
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

  // Returns true when an ancestor element between target and root can actually scroll vertically in the wheel direction.
  function hasScrollableAncestor(target, deltaY) {
    let el = target instanceof Element ? target : null;
    while (el && el !== document.documentElement && el !== document.body) {
      const style = getComputedStyle(el);
      const oy = style.overflowY;
      if ((oy === "auto" || oy === "scroll" || oy === "overlay") && el.scrollHeight > el.clientHeight + 2) {
        if (deltaY > 0 && el.scrollTop + el.clientHeight < el.scrollHeight - 1) return true;
        if (deltaY < 0 && el.scrollTop > 1) return true;
      }
      el = el.parentElement;
    }
    return false;
  }

  // Forward trusted Ctrl/Meta+wheel (zoom/pinch) and plain wheel on fixed non-scrollable canvases (such as Slides) to the host stage.
  addEventListener("wheel", event => {
    if (!event.isTrusted) return;
    if (event.ctrlKey || event.metaKey) {
      event.preventDefault();
      notify("artifact/stage.wheel", { deltaY: event.deltaY, deltaX: event.deltaX, clientX: event.clientX, clientY: event.clientY, ctrlKey: event.ctrlKey, metaKey: event.metaKey });
      return;
    }
    if (document.documentElement.scrollHeight <= window.innerHeight + 2 && Math.abs(event.deltaY) >= 4 && !hasScrollableAncestor(event.target, event.deltaY)) {
      notify("artifact/stage.wheel", { deltaY: event.deltaY, deltaX: event.deltaX, clientX: event.clientX, clientY: event.clientY, ctrlKey: false, metaKey: false });
    }
  }, { passive: false, capture: true });
  addEventListener("keydown", event => {
    if (event.code === "Space" && !event.repeat && !editable(document.activeElement)) {
      notify("artifact/stage.key", { code: "Space", down: true });
    }
  }, true);
  addEventListener("keyup", event => {
    if (event.code === "Space") notify("artifact/stage.key", { code: "Space", down: false });
  }, true);

  // The document was read and ran the scripts it starts with: a page whose script never ends does not get here.
  const loaded = () => notify("artifact/loaded", {}, true);
  if (document.readyState === "loading") addEventListener("DOMContentLoaded", loaded, { once: true }); else loaded();

  // The first message carries the port of all the others. It says nothing of the page but the path of its document.
  window.parent.postMessage({ jsonrpc: "2.0", id: 0, method: "artifact/initialize", params: { bridgeVersion, path } }, "*", [channel.port2]);
})();
