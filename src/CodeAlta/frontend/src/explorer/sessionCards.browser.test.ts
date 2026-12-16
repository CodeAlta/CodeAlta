import assert from "node:assert/strict";
import test from "node:test";
import { edge, withCanvas } from "../statistics/browserHarness";
import { testLimit } from "../testTime";

const options = {
  entry: "../explorer/sessionCards.mount.tsx",
  fixture: "cardsFixture",
  styles: ["../labels/labels.css", "../explorer/explorer.css", "../explorer/sessionCards.css"],
} as const;

test("a filter reset takes the latest order even when the rail snapshot is unchanged", { skip: !edge, timeout: testLimit(60_000) }, async () => {
  await withCanvas(async page => {
    assert.deepEqual(await page.evaluate(`[
      cardsFixture.rail("", false),
      cardsFixture.rail("", true),
      cardsFixture.rail("query", true),
      cardsFixture.rail("query", false),
      cardsFixture.rail("", false)
    ]`), ["ab", "ab", "ba", "ba", "ab"]);
    // Losing the window during a drag may leave no pointerup in this document.
    await page.evaluate(`(() => {
      document.getElementById("rail").dispatchEvent(new PointerEvent("pointerdown", { bubbles: true }));
      cardsFixture.rail("", true);
      window.dispatchEvent(new Event("blur"));
    })()`);
    await page.until(`document.getElementById("rail").textContent === "ba"`, "the pending order settles after focus loss");
  }, options);
});

test("flattened card feed orders active first across projects & Chats, aligns sub-session dots horizontally, hides labels on sub-sessions, and preserves keyboard navigation", { skip: !edge, timeout: testLimit(240_000) }, async () => {
  await withCanvas(async page => {
    await page.evaluate(`cardsFixture.render(240, "dark")`);
    await page.until(`document.querySelectorAll('.session-card-row').length === 3`, "3 top-level cards across proj-1, Chats, and proj-2 with sub-sessions collapsed");

    // Flattened most-recent-first ordering across all projects and Chats, with clear active vs inactive activity markers.
    assert.deepEqual(
      await page.evaluate(`Array.from(document.querySelectorAll('.session-card-row')).map(el => el.getAttribute('data-session-id'))`),
      ["chat-1", "p-parent", "p2-idle"],
    );
    assert.equal(await page.evaluate(`document.querySelector('[data-session-id="p-parent"]').getAttribute('data-card-activity')`), "active");
    assert.equal(await page.evaluate(`document.querySelector('[data-session-id="p2-idle"]').getAttribute('data-card-activity')`), "inactive");

    // Top-level cards subtly fold project & labels: proj-1 avoids duplicating "CodeAlta" label, proj-2 shows "Parsers" project label.
    assert.deepEqual(
      await page.evaluate(`Array.from(document.querySelectorAll('[data-session-id="p-parent"] .session-card-labels .label-badge-name')).map(el => el.textContent)`),
      ["feature", "urgent"],
    );
    assert.deepEqual(
      await page.evaluate(`Array.from(document.querySelectorAll('[data-session-id="p2-idle"] .session-card-labels .label-badge-name')).map(el => el.textContent)`),
      ["Parsers"],
    );
    assert.equal(await page.evaluate(`document.querySelector('[data-session-id="chat-1"] .session-card-project-name').textContent`), "Chats");

    // Integrated colored strip appears on labeled top-level cards (multi-color when both session & project labels have colors) and keeps button as :first-child.
    assert.equal(await page.evaluate(`document.querySelectorAll('[data-session-id="p-parent"] .session-card-strip-segment').length`), 3, "p-parent renders multi-color integrated strip (2 session + 1 project label colors)");
    assert.equal(await page.evaluate(`document.querySelectorAll('[data-session-id="p2-idle"] .session-card-strip-segment').length`), 1, "p2-idle renders single-color integrated strip for Parsers label");
    assert.equal(await page.evaluate(`document.querySelectorAll('[data-session-id="chat-1"] .session-card-strip-segment').length`), 1, "labeled Chats card renders single-color strip for its session label");
    assert.equal(await page.evaluate(`document.querySelectorAll('.session-card-row > button:first-child').length`), 3, "main button stays :first-child when strip is present");

    // Provider + distinct model icons: claude-code+opus => 2 icons; gemini+gemini => 1 icon.
    assert.equal(await page.evaluate(`document.querySelectorAll('[data-session-id="p-parent"] .session-card-icons .session-icon').length`), 2);
    assert.equal(await page.evaluate(`document.querySelectorAll('[data-session-id="chat-1"] .session-card-icons .session-icon').length`), 1);

    // Collapsed sub-sessions bar shows horizontal dots (NEVER stacked vertically!) and smart active/waiting counts.
    const dotRects = await page.evaluate<{ top: number; left: number }[]>(
      `Array.from(document.querySelectorAll('[data-session-id="p-parent"] .session-card-subdot')).map(el => ({ top: Math.round(el.getBoundingClientRect().top), left: Math.round(el.getBoundingClientRect().left) }))`,
    );
    assert.equal(dotRects.length, 2);
    assert.equal(dotRects[0].top, dotRects[1].top, "sub-session status dots must align horizontally");
    assert.ok(dotRects[1].left > dotRects[0].left, "second sub-session dot must sit to the right of the first");
    const barText = await page.evaluate<string>(`document.querySelector('[data-session-id="p-parent"] .session-card-subagents').textContent`);
    assert.match(barText, /2 sub-sessions/);
    assert.match(barText, /1 waiting/);
    assert.match(barText, /1 active/);

    // Expand sub-sessions without opening the parent.
    await page.click('[data-session-id="p-parent"] .session-card-subagents');
    await page.until(`document.querySelectorAll('.session-card-row').length === 5`, "sub-sessions expanded");
    assert.deepEqual(await page.evaluate(`cardsFixture.state.actions`), []);

    // Sub-session cards have tree connector rails AFTER the main button (preserving > button:first-child) and NEVER show labels or color strips.
    assert.equal(await page.evaluate(`document.querySelectorAll('.session-card-sub > button:first-child').length`), 2, "main button stays :first-child on sub-session cards");
    assert.equal(await page.evaluate(`document.querySelectorAll('.session-card-sub .session-card-rails').length`), 2);
    assert.equal(await page.evaluate(`document.querySelectorAll('.session-card-sub .session-card-labels').length`), 0);
    assert.equal(await page.evaluate(`document.querySelectorAll('.session-card-sub .session-card-strip').length`), 0);

    // Keyboard ArrowDown reaches expanded sub-session cards, keeps main button as :first-child for row shortcuts (Codex #1), and ArrowLeft returns to parent.
    await page.evaluate(`document.querySelector('[data-session-id="p-parent"] > button:first-child').focus()`);
    await page.key("ArrowDown", 40);
    assert.equal(await page.evaluate(`document.activeElement?.closest('.session-card-row')?.getAttribute('data-session-id')`), "p-child-2", "ArrowDown steps into first expanded sub-session card (newest child)");
    assert.equal(await page.evaluate(`document.activeElement === document.activeElement?.parentElement?.firstElementChild`), true, "focused sub-session button is firstElementChild for shortcuts and OverflowTip");
    await page.key("ArrowLeft", 37);
    assert.equal(await page.evaluate(`document.activeElement?.closest('.session-card-row')?.getAttribute('data-session-id')`), "p-parent", "ArrowLeft from sub-session card steps back to its parent card");

    // Meta row stays single-line (no wrapping when live status + model + effort are shown together, preventing height jumps).
    const metaHeight = await page.evaluate<number>(`document.querySelector('[data-session-id="p-parent"] .session-card-meta').getBoundingClientRect().height`);
    assert.ok(metaHeight <= 20, `meta row stays single-line with Working status (got ${metaHeight}px)`);

    // Uniform 11px left gutter across all top-level cards (no ragged left edge between stripped and unstripped cards).
    const gutters = await page.evaluate<string[]>(`Array.from(document.querySelectorAll('.session-card-row[data-card-depth="0"] > button.session-card-main')).map(el => getComputedStyle(el).paddingLeft)`);
    assert.deepEqual(gutters, ["11px", "11px", "11px"]);

    // No horizontal overflow at narrow 240px width in both dark and light themes (with sub-sessions expanded!).
    const checkOverflow = async (theme: string) => {
      const metrics = await page.evaluate<{ scrollWidth: number; clientWidth: number }>(`(() => {
        const feed = document.querySelector('.session-cards-feed');
        return { scrollWidth: feed.scrollWidth, clientWidth: feed.clientWidth };
      })()`);
      assert.ok(metrics.scrollWidth <= metrics.clientWidth + 1, `no horizontal overflow in ${theme}: ${JSON.stringify(metrics)}`);
    };
    await checkOverflow("dark");

    await page.evaluate(`cardsFixture.render(240, "light")`);
    await page.until(`document.querySelectorAll('.session-card-row').length === 3`, "light theme rendered");

    // In light theme, selected & live-state cards MUST keep their distinct surface colors (not overridden to plain white by theme specificity).
    const lightStyles = await page.evaluate<{ idleBg: string; runningBg: string; waitingBg: string }>(`(() => {
      const idleBg = getComputedStyle(document.querySelector('[data-session-id="p2-idle"]')).backgroundColor;
      const runningBg = getComputedStyle(document.querySelector('[data-session-id="p-parent"]')).backgroundColor;
      const waitingEl = document.querySelector('[data-session-id="chat-1"]');
      waitingEl.setAttribute('data-card-state', 'waiting');
      const waitingBg = getComputedStyle(waitingEl).backgroundColor;
      waitingEl.setAttribute('data-card-state', 'idle');
      return { idleBg, runningBg, waitingBg };
    })()`);
    assert.notEqual(lightStyles.runningBg, lightStyles.idleBg, `light theme running card must stand out from idle (${JSON.stringify(lightStyles)})`);
    assert.notEqual(lightStyles.waitingBg, lightStyles.idleBg, `light theme waiting card must stand out from idle (${JSON.stringify(lightStyles)})`);

    await page.click('[data-session-id="p-parent"] .session-card-subagents');
    await page.until(`document.querySelectorAll('.session-card-row').length === 5`, "sub-sessions expanded in light theme");
    await checkOverflow("light");
  }, options);
});
