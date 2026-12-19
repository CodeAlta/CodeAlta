namespace CodeAlta.Plugin.Slides.Compile;

/// <summary>
/// The board of all slides of the offline player: a grid of small copies of the slides, made from the slides of the page
/// itself, with a box that finds a slide by its number or its title. <c>G</c> opens it in an offline deck; the position of
/// the player and the bar of <see cref="SlidesNavigationRuntime"/> open it with a click. A window that shows the player
/// in a frame and has a board of its own says so (<c>cmd: 'host'</c>), and is told when <c>G</c> is pressed instead.
/// </summary>
internal static class SlidesOverviewRuntime
{
    /// <summary>The picture of a grid, for what opens the board.</summary>
    internal const string GridIcon = """<svg viewBox="0 0 16 16" aria-hidden="true"><rect x="1.5" y="1.5" width="5.5" height="5.5" rx="1.3"/><rect x="9" y="1.5" width="5.5" height="5.5" rx="1.3"/><rect x="1.5" y="9" width="5.5" height="5.5" rx="1.3"/><rect x="9" y="9" width="5.5" height="5.5" rx="1.3"/></svg>""";

    /// <summary>
    /// The style of the board, for the style sheet of the player. Nothing between the page and a copy sets a property
    /// that a slide inherits (font, color, alignment): a copy reads as its slide does.
    /// </summary>
    internal const string Css = """
            .deck-board { position: fixed; inset: 0; z-index: 10001; display: none; flex-direction: column; background: rgba(7,11,20,0.94); -webkit-backdrop-filter: blur(18px) saturate(1.2); backdrop-filter: blur(18px) saturate(1.2); outline: 0; }
            html[data-deck-board="true"] .deck-board { display: flex; animation: deck-board-in 160ms ease-out; }
            @keyframes deck-board-in { from { opacity: 0; } }
            .deck-board-bar { flex: none; display: flex; align-items: center; gap: 14px; padding: 16px clamp(14px, 4vw, 56px) 14px; color: #f8fafc; font: 400 14px/1.2 system-ui, -apple-system, "Segoe UI", sans-serif; text-align: left; letter-spacing: normal; }
            .deck-board-field { flex: 0 1 420px; min-width: 0; display: flex; align-items: center; gap: 9px; height: 40px; padding: 0 14px; border: 1px solid rgba(255,255,255,0.14); border-radius: 999px; background: rgba(255,255,255,0.07); transition: border-color 120ms ease, background-color 120ms ease; }
            .deck-board-field:focus-within { border-color: #60a5fa; background: rgba(255,255,255,0.1); }
            .deck-board-field svg { flex: none; width: 15px; height: 15px; fill: none; stroke: #94a3b8; stroke-width: 1.6; stroke-linecap: round; }
            .deck-board-find { flex: 1 1 auto; min-width: 0; height: 100%; margin: 0; padding: 0; border: 0; outline: 0; background: transparent; color: #f8fafc; font: inherit; font-size: 15px; }
            .deck-board-find::placeholder { color: #94a3b8; opacity: 1; }
            .deck-board-count { flex: none; margin-right: auto; color: #94a3b8; font-size: 13px; font-variant-numeric: tabular-nums; white-space: nowrap; }
            .deck-board-close { flex: none; display: grid; place-items: center; width: 40px; height: 40px; margin: 0; padding: 0; border: 0; border-radius: 50%; background: transparent; color: #cbd5e1; cursor: pointer; }
            .deck-board-close:hover, .deck-board-close:focus-visible { background: rgba(255,255,255,0.14); color: #fff; outline: 0; }
            .deck-board-close svg { width: 16px; height: 16px; fill: none; stroke: currentColor; stroke-width: 1.8; stroke-linecap: round; }
            .deck-board-grid { position: relative; flex: 1 1 auto; min-height: 0; overflow-y: auto; overscroll-behavior: contain; display: grid; grid-template-columns: repeat(auto-fill, minmax(232px, 1fr)); align-content: start; gap: 22px 18px; padding: 6px clamp(14px, 4vw, 56px) 40px; scrollbar-width: thin; scrollbar-color: rgba(255,255,255,0.22) transparent; }
            .deck-board-cell { display: block; min-width: 0; border-radius: 10px; cursor: pointer; -webkit-tap-highlight-color: transparent; }
            .deck-board-cell[hidden] { display: none; }
            .deck-board-thumb { position: relative; overflow: hidden; aspect-ratio: var(--deck-board-ratio, 16 / 9); border-radius: 8px; background: #0f172a; box-shadow: 0 0 0 1px rgba(255,255,255,0.13), 0 8px 22px rgba(0,0,0,0.35); transition: box-shadow 120ms ease, transform 120ms ease; }
            .deck-board-copy { position: absolute; top: 0; left: 0; width: var(--deck-board-w); height: var(--deck-board-h); transform-origin: 0 0; transform: scale(var(--deck-board-scale, 0.12)); pointer-events: none; }
            .deck-board-copy *, .deck-board-copy *::before, .deck-board-copy *::after { animation: none !important; transition: none !important; }
            @media (hover: hover) { .deck-board-cell:hover .deck-board-thumb { box-shadow: 0 0 0 1px rgba(255,255,255,0.45), 0 10px 26px rgba(0,0,0,0.45); transform: translateY(-1px); } }
            .deck-board-cell[data-selected] .deck-board-thumb { box-shadow: 0 0 0 2px #60a5fa, 0 0 0 6px rgba(96,165,250,0.22), 0 10px 26px rgba(0,0,0,0.45); }
            .deck-board-caption { display: flex; align-items: center; gap: 8px; min-width: 0; padding: 9px 2px 0; color: #cbd5e1; font: 400 12.5px/1.3 system-ui, -apple-system, "Segoe UI", sans-serif; text-align: left; letter-spacing: normal; text-transform: none; }
            .deck-board-num { flex: none; min-width: 24px; padding: 2px 6px; border-radius: 6px; background: rgba(255,255,255,0.1); color: #e2e8f0; font-weight: 600; font-size: 11.5px; font-variant-numeric: tabular-nums; text-align: center; }
            .deck-board-title { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
            .deck-board-cell[data-current] .deck-board-num { background: #2563eb; color: #fff; }
            .deck-board-cell[data-current] .deck-board-title, .deck-board-cell[data-selected] .deck-board-title { color: #f8fafc; }
            .deck-board-none { position: absolute; top: 45%; left: 0; right: 0; margin: 0; color: #94a3b8; font: 400 15px/1.3 system-ui, -apple-system, "Segoe UI", sans-serif; text-align: center; }
            .deck-board-none[hidden] { display: none; }
            @media (max-width: 640px) {
              .deck-board-bar { gap: 10px; padding: 10px 12px; }
              .deck-board-field { flex-basis: 100%; }
              .deck-board-find { font-size: 16px; }
              .deck-board-grid { grid-template-columns: repeat(auto-fill, minmax(140px, 1fr)); gap: 16px 10px; padding: 4px 12px 28px; }
            }
            /* A phone held sideways: a low bar, and slides small enough for two rows. */
            @media (max-height: 500px) {
              .deck-board-bar { padding: 8px max(12px, env(safe-area-inset-right)) 8px max(12px, env(safe-area-inset-left)); }
              .deck-board-field, .deck-board-close { height: 36px; }
              .deck-board-close { width: 36px; }
              .deck-board-grid { grid-template-columns: repeat(auto-fill, minmax(150px, 1fr)); gap: 14px 10px; padding: 4px max(12px, env(safe-area-inset-right)) 20px max(12px, env(safe-area-inset-left)); }
              .deck-board-caption { padding-top: 6px; }
            }
            @media (prefers-reduced-motion: reduce) { html[data-deck-board="true"] .deck-board { animation: none; } .deck-board-thumb { transition: none; } }

        """;

    /// <summary>
    /// The script of the board, inside the function of the player after it defines <c>slides</c>, <c>w</c>, <c>h</c>,
    /// <c>idx</c> and <c>show</c>, and before it defines <c>wake</c>: it defines <c>overview</c> and <c>hostOverview</c>.
    /// </summary>
    internal const string Script = """
            // Desktop owns the board from the first keystroke. Other hosts can opt in with the host command.
            let hostOverview = desktopShow && embedded;
            // The board of all slides: small copies of the slides in a grid, and a box that finds one by its number or its title.
            const overview = (() => {
              const root = document.documentElement;
              let board = null, grid = null, find = null, close = null, count = null, none = null, seen = null;
              let cells = [], shown = [], selected = -1, stills = false, opener = null;
              const inertDocument = document.createElement('template').content.ownerDocument;
              const isOpen = () => root.dataset.deckBoard === 'true';
              const titleOf = (n) => slides[n].dataset.title || '';
              const make = (tag, className, text) => {
                const el = document.createElement(tag);
                el.className = className;
                if (text !== undefined) el.textContent = text;
                return el;
              };

              // The copy of a slide: nothing in it runs, plays or takes the focus, every build step shows, and its ids
              // are its own, with what names them inside it (a gradient, a marker, the style of a diagram).
              const copyOf = (n) => {
                const copy = make('div', 'deck-board-copy');
                copy.inert = true;
                copy.setAttribute('aria-hidden', 'true');
                // Import into a template document first: even detached media can start loading in a live document.
                const fragment = inertDocument.createDocumentFragment();
                for (const child of slides[n].children) fragment.appendChild(inertDocument.importNode(child, true));
                const canvases = slides[n].querySelectorAll('canvas');
                fragment.querySelectorAll('canvas').forEach((canvas, i) => {
                  // Shader stills use the poster baked by the player. Other canvases need a bitmap, not just cloned markup.
                  if (canvas.classList.contains('slide-shader-canvas')) canvas.remove();
                  else if (canvas.width && canvas.height) canvas.getContext('2d')?.drawImage(canvases[i], 0, 0);
                });
                for (const el of fragment.querySelectorAll('script, iframe, object, embed, audio, source[src], track, animate, animateMotion, animateTransform, set')) el.remove();
                for (const media of fragment.querySelectorAll('video')) {
                  media.removeAttribute('src');
                  media.removeAttribute('autoplay');
                  media.removeAttribute('controls');
                  media.preload = 'none';
                }
                for (const el of fragment.querySelectorAll('[data-step-state]')) {
                  el.removeAttribute('data-step-state');
                  el.removeAttribute('aria-hidden');
                }
                const ids = new Map();
                let serial = 0;
                for (const el of fragment.querySelectorAll('[id]')) {
                  let id;
                  do { id = `deck-copy-${n}-${++serial}`; } while (document.getElementById(id));
                  if (!ids.has(el.id)) ids.set(el.id, id);
                  el.id = id;
                }
                const urls = text => text.replace(/url\(\s*(['"]?)#([^\s'"()]+)\1\s*\)/gi,
                  (all, quote, id) => ids.has(id) ? 'url(#' + ids.get(id) + ')' : all);
                for (const el of fragment.querySelectorAll('*')) {
                  for (const attr of Array.from(el.attributes)) {
                    const {name, value} = attr;
                    if (/^on/i.test(name) || name === 'autofocus') el.removeAttributeNode(attr);
                    else if (ids.size && /^(for|headers|list|aria-(labelledby|describedby|controls|owns|details|activedescendant|errormessage|flowto))$/.test(name))
                      attr.value = value.replace(/\S+/g, id => ids.get(id) ?? id);
                    else if ((name === 'href' || name === 'xlink:href') && value.startsWith('#') && ids.has(value.slice(1)))
                      attr.value = '#' + ids.get(value.slice(1));
                    else if (ids.size && value.includes('#') && /^(style|fill|stroke|clip-path|filter|mask|marker.*)$/.test(name))
                      attr.value = urls(value);
                  }
                  if (ids.size && el.localName === 'style') {
                    const css = el.textContent.replace(/#([\w-]+)(?=[^{}]*\{)/g, (all, id) => ids.has(id) ? '#' + ids.get(id) : all);
                    el.textContent = urls(css);
                  }
                }
                copy.appendChild(fragment);
                return copy;
              };
              // Only the slides near the visible part of the board hold a copy.
              const mount = (cell) => { if (!cell.firstChild.firstChild) cell.firstChild.appendChild(copyOf(Number(cell.dataset.n))); };
              const unmount = (cell) => cell.firstChild.replaceChildren();

              const scale = () => {
                const thumb = cells[shown.length ? shown[0] : 0]?.firstChild;
                if (thumb && thumb.clientWidth > 0) grid.style.setProperty('--deck-board-scale', String(thumb.clientWidth / w));
              };
              const reveal = (cell, center) => {
                const top = cell.offsetTop, bottom = top + cell.offsetHeight, room = 18;
                if (center) grid.scrollTop = top - (grid.clientHeight - cell.offsetHeight) / 2;
                else if (top - room < grid.scrollTop) grid.scrollTop = top - room;
                else if (bottom + room > grid.scrollTop + grid.clientHeight) grid.scrollTop = bottom + room - grid.clientHeight;
              };
              const select = (n, center) => {
                if (selected >= 0) {
                  cells[selected].removeAttribute('data-selected');
                  cells[selected].setAttribute('aria-selected', 'false');
                }
                selected = n;
                if (n < 0) { find.removeAttribute('aria-activedescendant'); return; }
                cells[n].setAttribute('data-selected', 'true');
                cells[n].setAttribute('aria-selected', 'true');
                find.setAttribute('aria-activedescendant', cells[n].id);
                reveal(cells[n], center);
              };
              // What is typed keeps the slides whose number starts with it or whose title holds it. The slide that
              // has exactly that number is selected, so that a number and Enter go to it; else the first one kept.
              const filter = () => {
                const query = find.value.trim().toLowerCase();
                let exact = -1;
                shown = [];
                cells.forEach((cell, n) => {
                  const number = String(n + 1);
                  const keep = !query || number.startsWith(query) || titleOf(n).toLowerCase().includes(query);
                  cell.hidden = !keep;
                  if (keep) shown.push(n);
                  if (number === query) exact = n;
                });
                count.textContent = query ? `${shown.length} of ${cells.length}` : cells.length === 1 ? '1 slide' : `${cells.length} slides`;
                none.hidden = shown.length > 0;
                scale();
                select(!query ? idx : exact >= 0 ? exact : shown.length ? shown[0] : -1, !query);
              };

              const build = () => {
                board = make('div', 'deck-board');
                board.id = 'deck-board';
                board.tabIndex = -1;
                board.setAttribute('role', 'dialog');
                board.setAttribute('aria-modal', 'true');
                board.setAttribute('aria-label', 'All slides');
                board.style.setProperty('--deck-board-w', w + 'px');
                board.style.setProperty('--deck-board-h', h + 'px');
                board.style.setProperty('--deck-board-ratio', `${w} / ${h}`);
                const bar = make('div', 'deck-board-bar');
                const field = make('label', 'deck-board-field');
                field.innerHTML = '<svg viewBox="0 0 16 16" aria-hidden="true"><circle cx="7" cy="7" r="4.6"/><path d="M10.4 10.4 14 14"/></svg>';
                find = make('input', 'deck-board-find');
                find.type = 'text';
                find.placeholder = 'Slide number or title';
                find.autocomplete = 'off';
                find.spellcheck = false;
                find.setAttribute('inputmode', 'search');
                find.setAttribute('enterkeyhint', 'go');
                find.setAttribute('role', 'combobox');
                find.setAttribute('aria-label', 'Find a slide');
                find.setAttribute('aria-expanded', 'true');
                find.setAttribute('aria-controls', 'deck-board-grid');
                field.appendChild(find);
                count = make('span', 'deck-board-count');
                count.setAttribute('aria-live', 'polite');
                close = make('button', 'deck-board-close');
                close.type = 'button';
                close.title = 'Close (Esc)';
                close.setAttribute('aria-label', 'Close');
                close.innerHTML = '<svg viewBox="0 0 16 16" aria-hidden="true"><path d="M3.5 3.5l9 9M12.5 3.5l-9 9"/></svg>';
                bar.append(field, count, close);
                grid = make('div', 'deck-board-grid');
                grid.id = 'deck-board-grid';
                grid.setAttribute('role', 'listbox');
                grid.setAttribute('aria-label', 'Slides');
                cells = slides.map((slide, n) => {
                  const title = titleOf(n);
                  const cell = make('div', 'deck-board-cell');
                  cell.id = `deck-board-slide-${n + 1}`;
                  cell.dataset.n = String(n);
                  cell.setAttribute('role', 'option');
                  cell.setAttribute('aria-selected', 'false');
                  cell.setAttribute('aria-label', title ? `Slide ${n + 1}: ${title}` : `Slide ${n + 1}`);
                  const caption = make('div', 'deck-board-caption');
                  caption.append(make('span', 'deck-board-num', String(n + 1)), make('span', 'deck-board-title', title));
                  cell.append(make('div', 'deck-board-thumb'), caption);
                  grid.appendChild(cell);
                  return cell;
                });
                none = make('p', 'deck-board-none', 'No slide matches');
                none.hidden = true;
                board.append(bar, grid, none);
                document.body.appendChild(board);

                find.addEventListener('input', filter);
                close.addEventListener('click', hide);
                grid.addEventListener('click', (e) => {
                  const cell = e.target instanceof Element ? e.target.closest('.deck-board-cell') : null;
                  if (cell) pick(Number(cell.dataset.n));
                });
                const resize = () => {
                  if (!isOpen()) return;
                  scale();
                  if (selected >= 0) reveal(cells[selected], false);
                };
                if ('ResizeObserver' in window) new ResizeObserver(resize).observe(grid);
                else window.addEventListener('resize', resize);
                if ('IntersectionObserver' in window) {
                  seen = new IntersectionObserver((entries) => {
                    if (isOpen()) for (const entry of entries) (entry.isIntersecting ? mount : unmount)(entry.target);
                  }, { root: grid, rootMargin: '60% 0px' });
                }
              };

              const open = () => {
                if (desktopShow || hostOverview || isOpen() || !slides.length || getState().blackout) return;
                opener = document.activeElement;
                wake();
                if (!board) build();
                root.dataset.deckBoard = 'true';
                cells.forEach((cell, n) => {
                  cell.toggleAttribute('data-current', n === idx);
                  cell.setAttribute('aria-current', String(n === idx));
                });
                find.value = '';
                filter();
                if (seen) cells.forEach(cell => seen.observe(cell));
                else cells.forEach(mount);
                // A finger gets the box when it asks for it: the keyboard of a phone would hide half of the slides.
                (window.matchMedia && window.matchMedia('(pointer: coarse)').matches ? board : find).focus({ preventScroll: true });
                // A moving background gives its slide a still picture, once: the copies made after it show it.
                if (!stills && typeof window.__codealtaFreezeShadersAsync === 'function') {
                  stills = true;
                  Promise.resolve().then(() => window.__codealtaFreezeShadersAsync(null)).finally(() => {
                    window.__codealtaResumeShaders?.();
                  }).then(() => {
                    if (!isOpen()) return;
                    for (const cell of cells) {
                      if (cell.firstChild.firstChild && slides[Number(cell.dataset.n)].querySelector('.slide-shader-bg')) { unmount(cell); mount(cell); }
                    }
                  }).catch(() => { stills = false; });
                }
              };
              function hide() {
                if (!isOpen()) return;
                delete root.dataset.deckBoard;
                seen?.disconnect();
                seen?.takeRecords();
                for (const cell of cells) if (cell.firstChild.firstChild) unmount(cell);
                if (opener instanceof HTMLElement && opener.isConnected) opener.focus({ preventScroll: true });
                opener = null;
                wake();
              }
              function pick(n) {
                hide();
                if (n !== idx) show(n, 0);
              }

              // The keys while the board is open: the arrows walk the grid, Enter goes to the selected slide, Escape closes.
              const key = (e) => {
                if (e.key === 'Escape') { e.preventDefault(); hide(); return; }
                if (e.key === 'Tab') { e.preventDefault(); (document.activeElement === find ? close : find).focus(); return; }
                if (e.key === 'Enter') {
                  if (e.target === close) return;
                  e.preventDefault();
                  if (selected >= 0) pick(selected);
                  return;
                }
                const last = shown.length - 1;
                const at = shown.indexOf(selected);
                const top = last >= 0 ? cells[shown[0]].offsetTop : 0;
                let columns = shown.findIndex((n) => cells[n].offsetTop !== top);
                if (columns < 0) columns = Math.max(1, shown.length);
                const row = last >= columns ? cells[shown[columns]].offsetTop - top : grid.clientHeight;
                const page = columns * Math.max(1, Math.floor(grid.clientHeight / Math.max(1, row)));
                let to;
                if (e.key === 'ArrowRight') to = at + 1;
                else if (e.key === 'ArrowLeft') to = at - 1;
                else if (e.key === 'ArrowDown') to = at + columns;
                else if (e.key === 'ArrowUp') to = at - columns;
                else if (e.key === 'PageDown') to = at + page;
                else if (e.key === 'PageUp') to = at - page;
                else if (e.key === 'Home' && !find.value) to = 0;
                else if (e.key === 'End' && !find.value) to = last;
                else {
                  // A letter or a digit typed beside the box goes into it.
                  if (e.target !== find && e.key.length === 1 && e.key !== ' ') find.focus({ preventScroll: true });
                  return;
                }
                e.preventDefault();
                if (last < 0) return;
                // Up on the first row stays; down past the last slide goes to it from a row above, and stays on its row.
                if (to < 0) to = e.key === 'ArrowUp' ? at : 0;
                if (to > last) to = e.key !== 'ArrowDown' || Math.floor(at / columns) < Math.floor(last / columns) ? last : at;
                select(shown[Math.max(0, to)], false);
              };

              return { isOpen, open, close: hide, toggle: () => (isOpen() ? hide() : open()), key };
            })();

        """;
}
