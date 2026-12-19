using System.Text;

namespace CodeAlta.Plugin.Slides.Compile;

/// <summary>
/// The ways an offline HTML deck moves between slides besides the keys, which always work. Exports choose them, so that
/// a published deck works on a phone; the player of CodeAlta itself (<c>generated/index.html</c>, presentation shows)
/// keeps the keys only.
/// </summary>
/// <param name="Buttons">Buttons for the previous and the next slide under the slide, with the position, which opens the board of all slides.</param>
/// <param name="Tap">A tap or a click on the slide: the left third goes back, the rest goes on.</param>
/// <param name="Swipe">A swipe to the left goes on, to the right goes back.</param>
/// <param name="Address">The address shows the slide (<c>#5</c>), and opens the slide it names.</param>
public readonly record struct SlidesPlayerNavigation(bool Buttons, bool Tap, bool Swipe, bool Address)
{
    /// <summary>Gets the keys only, as the player of CodeAlta has.</summary>
    public static SlidesPlayerNavigation KeysOnly => default;

    /// <summary>Gets whether any way besides the keys is chosen.</summary>
    public bool Any => Buttons || Tap || Swipe || Address;
}

/// <summary>
/// The style, bar and script of <see cref="SlidesPlayerNavigation"/>, placed at the end of the body after the player's
/// script. They drive the player through <c>window.__codealtaPresentCommand</c> and <c>window.__codealtaPresentState</c>,
/// follow it through the <c>codealta:slide-changed</c> event, and stay off when the player runs in a frame, whose
/// window has its own controls.
/// </summary>
internal static class SlidesNavigationRuntime
{
    private const string ButtonsMarkup = $$"""
          <style>
            .deck-nav { position: fixed; left: 50%; bottom: max(14px, env(safe-area-inset-bottom)); transform: translateX(-50%); z-index: 100; display: none; align-items: center; gap: 4px; padding: 4px; border-radius: 999px; background: rgba(15,23,42,0.8); color: #f8fafc; font: 600 14px/1 system-ui, sans-serif; font-variant-numeric: tabular-nums; transition: opacity 240ms ease; user-select: none; -webkit-user-select: none; }
            html[data-deck-nav="true"] .deck-nav { display: flex; }
            html[data-deck-nav="true"] .deck-hud { display: none; }
            .deck-nav button { width: 44px; height: 44px; padding: 0 0 4px; border: 0; border-radius: 50%; background: transparent; color: inherit; font: 400 28px/1 system-ui, sans-serif; cursor: pointer; }
            .deck-nav button:hover:not(:disabled) { background: rgba(255,255,255,0.14); }
            .deck-nav button:disabled { opacity: 0.3; cursor: default; }
            /* With Tap or click: the button that a click where the pointer is would press stands out, the other steps back. */
            .deck-nav[data-aim="prev"] button[data-go="prev"]:not(:disabled), .deck-nav[data-aim="next"] button[data-go="next"]:not(:disabled) { background: rgba(255,255,255,0.18); }
            .deck-nav[data-aim="prev"] button[data-go="next"]:not(:disabled), .deck-nav[data-aim="next"] button[data-go="prev"]:not(:disabled) { opacity: 0.45; }
            /* The position: a click on it opens the board of all slides. */
            .deck-nav button.deck-nav-board { display: inline-flex; align-items: center; justify-content: center; gap: 8px; width: auto; min-width: 62px; height: 36px; padding: 0 12px; border-radius: 999px; font: inherit; }
            .deck-nav-board svg { flex: none; width: 13px; height: 13px; fill: currentColor; opacity: 0.72; }
            .deck-nav-board:hover svg { opacity: 1; }
            @media (hover: hover) { html[data-pointer-idle="true"] .deck-nav { opacity: 0.3; } }
            /* A phone held sideways: the slide fills the height, so the buttons go to its sides, in the strips beside it, as in a slider; the slide shows its own number, and the board of all slides opens from the corner. */
            @media (max-height: 500px) {
              .deck-nav { left: max(6px, env(safe-area-inset-left)); right: max(6px, env(safe-area-inset-right)); top: 50%; bottom: auto; transform: translateY(-50%); justify-content: space-between; padding: 0; background: transparent; pointer-events: none; }
              .deck-nav button { width: 40px; height: 40px; padding: 0 0 3px; font-size: 24px; background: rgba(15,23,42,0.8); pointer-events: auto; }
              .deck-nav button:hover:not(:disabled) { background: rgba(30,41,59,0.9); }
              .deck-nav button.deck-nav-board { position: absolute; left: 0; top: calc(50vh - 28px); top: calc(50dvh - 28px); width: 40px; min-width: 0; height: 40px; padding: 0; border-radius: 50%; }
              .deck-nav-board span { display: none; }
              .deck-nav-board svg { width: 15px; height: 15px; }
              html[data-pointer-idle="true"] .deck-nav { opacity: 0.3; }
            }
            @media print { .deck-nav { display: none !important; } }
          </style>
          <nav class="deck-nav" id="deck-nav" aria-label="Slides">
            <button type="button" data-go="prev" aria-label="Previous slide">&#8249;</button><button type="button" class="deck-nav-board" data-go="overview" aria-label="All slides" title="All slides (G)">{{SlidesOverviewRuntime.GridIcon}}<span></span></button><button type="button" data-go="next" aria-label="Next slide">&#8250;</button>
          </nav>

        """;

    // Follows the line that opens the function and sets `use`, the ways chosen.
    private const string Script = """
            const command = window.__codealtaPresentCommand, state = window.__codealtaPresentState;
            if (!command || !state || window.parent !== window) return;
            const nav = use.buttons ? document.getElementById('deck-nav') : null;
            const prev = nav ? nav.querySelector('[data-go="prev"]') : null, next = nav ? nav.querySelector('[data-go="next"]') : null;
            const label = nav ? nav.querySelector('.deck-nav-board span') : null;
            if (nav) document.documentElement.dataset.deckNav = 'true';

            const sync = () => {
              const s = state();
              if (!s.slideCount) return;
              if (nav) {
                label.textContent = `${s.index + 1} / ${s.slideCount}`;
                prev.disabled = s.index === 0 && s.step === 0;
                next.disabled = s.index === s.slideCount - 1 && s.step === s.maxStep;
              }
              // The address names the slide, unless it names something else of the page (#intro).
              if (use.address && (location.hash === '' || slideOfAddress() >= 0) && location.hash !== '#' + (s.index + 1)) {
                try { history.replaceState(null, '', '#' + (s.index + 1)); } catch {}
              }
            };
            // The number of a slide in the address (#5), counted from 0, or -1.
            function slideOfAddress() {
              const m = /^#(\d+)$/.exec(location.hash);
              const n = m ? Number(m[1]) : 0;
              return n >= 1 && n <= state().slideCount ? n - 1 : -1;
            }
            const elementOf = (target) => target instanceof Element ? target : target?.parentElement ?? null;
            // What a tap or a swipe leaves alone: the controls of the slide and of the page, and the board of all slides.
            const leftAlone = (target) => document.documentElement.dataset.deckBoard === 'true'
              || !!elementOf(target)?.closest('a, button, input, select, textarea, label, summary, video, audio, iframe, [contenteditable], [role="button"], .deck-board, .deck-nav');
            // The keys stay the player's: the bar and the address follow every change of slide or step.
            document.addEventListener('codealta:slide-changed', sync);

            if (nav) {
              nav.addEventListener('click', (e) => {
                e.stopPropagation();
                const button = elementOf(e.target)?.closest('button');
                if (button && !button.disabled) command({ cmd: button.dataset.go });
              });
              // Enter and Space press the focused button, not the player's keys, which would go on.
              nav.addEventListener('keydown', (e) => {
                if (e.key === 'Enter' || e.key === ' ') e.stopPropagation();
              });
            }
            // A swipe that moved the deck: the click a browser may send after it moves nothing more.
            let swipedAt = 0;
            if (use.tap) {
              // A tap or a click on the slide: the left third goes back, the rest goes on.
              document.addEventListener('click', (e) => {
                if (e.button !== 0 || e.metaKey || e.ctrlKey || e.altKey || e.shiftKey || Date.now() - swipedAt < 500 || leftAlone(e.target) || window.getSelection()?.toString()) return;
                command({ cmd: e.clientX < window.innerWidth / 3 ? 'prev' : 'next' });
              });
              if (nav) {
                // A mouse or a pen shows on the bar where a click would go; a finger has no pointer to follow.
                const aim = (value) => { if (value) nav.dataset.aim = value; else delete nav.dataset.aim; };
                document.addEventListener('pointermove', (e) => {
                  if (e.pointerType !== 'mouse' && e.pointerType !== 'pen') return;
                  aim(leftAlone(e.target) ? '' : e.clientX < window.innerWidth / 3 ? 'prev' : 'next');
                }, { passive: true });
                document.documentElement.addEventListener('pointerleave', () => aim(''));
              }
            }
            if (use.swipe) {
              let touchStart = null;
              document.addEventListener('touchstart', (e) => {
                touchStart = e.touches.length === 1 && !leftAlone(e.target) ? { x: e.touches[0].clientX, y: e.touches[0].clientY } : null;
              }, { passive: true });
              document.addEventListener('touchcancel', () => { touchStart = null; }, { passive: true });
              document.addEventListener('touchend', (e) => {
                const start = touchStart;
                touchStart = null;
                // A zoomed page pans with the finger instead.
                const touch = e.changedTouches[0];
                if (!start || !touch || leftAlone(e.target) || (window.visualViewport && window.visualViewport.scale > 1.01)) return;
                const dx = touch.clientX - start.x, dy = touch.clientY - start.y;
                if (Math.abs(dx) > 48 && Math.abs(dx) > Math.abs(dy) * 1.5) {
                  swipedAt = Date.now();
                  command({ cmd: dx < 0 ? 'next' : 'prev' });
                }
              }, { passive: true });
            }
            if (use.address) {
              const fromAddress = () => {
                const target = slideOfAddress();
                if (target >= 0 && target !== state().index) command({ cmd: 'jump', index: target });
                sync();
              };
              window.addEventListener('hashchange', fromAddress);
              fromAddress();
            } else {
              sync();
            }
          })();
          </script>

        """;

    /// <summary>Appends what <paramref name="navigation"/> chooses, or nothing for the keys only.</summary>
    internal static void Append(StringBuilder sb, SlidesPlayerNavigation navigation)
    {
        ArgumentNullException.ThrowIfNull(sb);
        if (!navigation.Any)
            return;
        if (navigation.Buttons)
            sb.Append(ButtonsMarkup);
        sb.Append("      <script>\n      (() => {\n        const use = { buttons: ").Append(Js(navigation.Buttons))
          .Append(", tap: ").Append(Js(navigation.Tap))
          .Append(", swipe: ").Append(Js(navigation.Swipe))
          .Append(", address: ").Append(Js(navigation.Address)).Append(" };\n")
          .Append(Script);
    }

    private static string Js(bool value) => value ? "true" : "false";
}
