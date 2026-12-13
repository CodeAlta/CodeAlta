import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import type { TimelineEvent } from "./contract";
import { session } from "./fixtureServer";
import { openPhone } from "./phoneBrowser";
import { testLimit } from "../testTime";

// Where the pictures of this test go, when a person wants to look at them.
const shots = process.env.CODEALTA_SHOTS ?? "";

test("the phone searches the sessions of the computer from the list, and a message found opens its session on the words", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const now = new Date().toISOString();
  const events: TimelineEvent[] = [];
  let seq = 0;
  // Thirty turns: the words are in an answer of the third, pages before the latest one.
  for (let turn = 0; turn < 30; turn++) {
    events.push({ seq: ++seq, at: now, kind: "user.message", text: `Prompt ${turn}.`, activityId: null });
    if (turn === 28) events.push({ seq: ++seq, at: now, kind: "assistant.reasoning", text: "Think about the parser.", activityId: null });
    const text = turn === 2 ? "Found it: the parser of the header runs twice." : turn === 28 ? "The parser also runs here." : `Answer ${turn}.`;
    events.push({ seq: ++seq, at: now, kind: "assistant.message", text, activityId: null, contentId: `answer-${turn}` });
  }
  const phone = await openPhone(server => {
    server.state.sessions = [
      session("s1", "Fix the parser", "p1", 1), session("s3", "Site header", "p2", 3), session("s2", "Parser speed", "p1", 5),
      ...Array.from({ length: 10 }, (_, index) => session(`other${index}`, `Other work ${index}`, "p2", 10 + index)),
    ];
    server.archived.set("old", session("old", "Old parser notes", "p1", 500));
    server.state.events.set("s3", events);
    server.state.messagesPerPage = 10;
    server.state.searchMessages = [{ sessionId: "s3", contentId: "answer-2", title: "Site header", project: "site", snippet: "…Found it: the parser of the header runs twice.", at: now, role: "assistant" }];
  }, shots);
  const { server, evaluate, waitFor, click, shot } = phone;
  const bar = ".list-search";
  const type = (text: string) => evaluate(`(() => { const box = document.querySelector("${bar} .find-bar-query"); box.value = ${JSON.stringify(text)}; box.dispatchEvent(new InputEvent("input", { bubbles: true })); })()`);
  const searches = () => server.requests.filter(request => request.path === "/api/search");
  const shownIds = (tab: string) => evaluate<string[]>(`[...document.querySelectorAll('.search-panel ul[aria-label="${tab}"] > li')].map(item => item.dataset.id ?? item.querySelector(".title").textContent)`);
  const selectedTab = () => evaluate<string>(`document.querySelector('.search-tab[aria-selected="true"]').dataset.tab`);
  const tabsShown = () => evaluate<string[]>(`[...document.querySelectorAll(".search-tab")].filter(tab => !tab.hidden).map(tab => tab.textContent)`);
  const results = 'document.querySelector(".search-panel ul")';
  const hidden = (selector: string) => evaluate<boolean>(`getComputedStyle(document.querySelector(${JSON.stringify(selector)})).display === "none"`);
  try {
    await phone.signIn();
    await click("#more");
    await waitFor('document.querySelectorAll("#sessions .row").length >= 12', "a list longer than the screen");
    await evaluate("window.scrollTo(0, 120)");
    const listScroll = await evaluate<number>("window.scrollY");
    assert.ok(listScroll > 0);

    // ---- The magnifier opens the box over the top bar, with the keyboard; a character searches nothing ----
    await click("#search");
    await waitFor(`!document.querySelector("${bar}").hidden`, "the box");
    assert.equal(await evaluate(`document.activeElement === document.querySelector("${bar} .find-bar-query")`), true, "the box has the keyboard");
    assert.equal(await evaluate(`document.querySelector("${bar}").getBoundingClientRect().top`), 0);
    assert.equal(await evaluate("history.state?.listSearch"), true, "an entry of its own in the history");
    await type("p");
    await new Promise(resolve => setTimeout(resolve, 400)); // not a limit
    assert.equal(searches().length, 0);
    assert.equal(await hidden("#sessions"), false, "the list stays");

    // ---- Typing waits for a pause: one search, whose results take the place of the list ----
    await evaluate(`(() => { const box = document.querySelector("${bar} .find-bar-query"); for (const text of ["pa", "pars", "parser"]) { box.value = text; box.dispatchEvent(new InputEvent("input", { bubbles: true })); } })()`);
    await waitFor(results, "the results");
    assert.deepEqual(searches().map(request => request.query), ["?q=parser"]);
    assert.equal(await hidden("#sessions"), true, "the results replace the list");
    assert.deepEqual(await tabsShown(), ["Sessions2", "Conversations1", "Archived1"], "a tab of each kind, with how many it holds");
    assert.equal(await selectedTab(), "sessions");
    assert.deepEqual(await shownIds("Sessions"), ["s1", "s2"]);
    assert.equal(await evaluate('document.querySelector(".search-row .card .title").textContent'), "Fix the parser", "a session found is a card of the list");
    assert.ok(await evaluate<boolean>(`document.querySelector(".search-results").getBoundingClientRect().top >= document.querySelector("${bar}").getBoundingClientRect().bottom - 1`), "under the box");
    assert.equal(await evaluate(`(() => { const tabs = getComputedStyle(document.querySelector(".search-tabs")); return tabs.position === "sticky" && Math.round(parseFloat(tabs.top) - document.querySelector("${bar}").getBoundingClientRect().bottom); })()`), 0, "the tabs stay right under the box while the results scroll");
    assert.ok(await evaluate<boolean>("document.documentElement.scrollWidth <= innerWidth"), "the results fit the phone");
    await shot("search-results.png");
    // Measure real narrow-phone layout, including the phone's largest text setting and double-digit counts.
    await phone.command("Emulation.setDeviceMetricsOverride", { width: 360, height: 844, deviceScaleFactor: 2, mobile: true });
    assert.equal(await evaluate(`(() => {
      const tabs = document.querySelector(".search-tabs"), counts = [...tabs.querySelectorAll(".search-tab-count")], before = counts.map(count => count.textContent);
      const root = document.documentElement, font = root.getAttribute("data-font-step");
      root.dataset.fontStep = "5";
      for (const count of counts) count.textContent = "30";
      const cut = [...tabs.querySelectorAll(".search-tab > :first-child")].filter(name => name.scrollWidth > name.clientWidth || name.getBoundingClientRect().right > innerWidth).length;
      if (font === null) root.removeAttribute("data-font-step"); else root.dataset.fontStep = font;
      counts.forEach((count, index) => { count.textContent = before[index]; });
      return cut;
    })()`), 0, "the names of the tabs fit a narrow phone");
    await phone.command("Emulation.setDeviceMetricsOverride", { width: 390, height: 844, deviceScaleFactor: 2, mobile: true });

    // ---- The tab of the messages shows them alone, the words marked ----
    await click("#search-tab-messages");
    await waitFor(`document.querySelector('.search-panel ul[aria-label="Conversations"]')`, "the messages");
    assert.equal(await selectedTab(), "messages");
    assert.equal(await evaluate('document.querySelectorAll(".search-panel .search-row").length'), 1, "the sessions are not shown with them");
    assert.deepEqual(await evaluate('[...document.querySelectorAll(".search-snippet mark")].map(e => e.textContent)'), ["parser"]);
    await shot("search-messages.png");

    // ---- A message opens its session, its find bar on the words, older pages read until the timeline holds them ----
    await click(".search-message");
    await waitFor(`location.hash === "#/session/s3"`, "the session of the message");
    await waitFor(`!document.querySelector(".session-find").hidden && document.querySelector(".session-find .find-bar-query").value === "parser"`, "the find bar on the words");
    await waitFor(`CSS.highlights.get("find-in-page-current")?.values().next().value?.startContainer.parentElement.closest("li")?.textContent.includes("the parser of the header")`,
      "the selected older message, not the newer message with the same word");
    assert.equal(await evaluate('document.querySelectorAll("#timeline li.activity[data-expanded=true]").length'), 0, "opening a result does not expand reasoning that also matched");
    assert.notEqual(await evaluate("document.activeElement?.className"), "find-bar-query", "no keyboard: the place is shown");
    assert.equal(await evaluate(`document.querySelector("${bar}").hidden`), true, "the search waits");
    await shot("search-opened.png");

    // ---- Back to the list: the results as they were, on their tab; ✕ brings the list back where it was ----
    await click("#back");
    await waitFor(`location.hash === "#/" && !document.querySelector("${bar}").hidden && ${results}`, "the results again");
    assert.equal(await evaluate(`document.querySelector("${bar} .find-bar-query").value`), "parser");
    assert.equal(await selectedTab(), "messages", "the tab the message was opened from");
    assert.equal(await evaluate("history.state?.listSearch"), true, "Back closes the search here too");
    await click(`${bar} .find-bar-close`);
    await waitFor(`document.querySelector("${bar}").hidden`, "the search closed");
    assert.equal(await hidden("#sessions"), false);
    assert.equal(await evaluate("history.state?.listSearch ?? false"), false);

    // ---- Opened again on the words looked for last; Back closes it, the list where it was ----
    await evaluate(`window.scrollTo(0, ${listScroll})`);
    await click("#search");
    await waitFor(results, "the results of the words looked for last");
    assert.equal(await selectedTab(), "sessions", "a search opened again starts on its first tab");
    await evaluate("history.back()");
    await waitFor(`document.querySelector("${bar}").hidden && getComputedStyle(document.querySelector("#sessions")).display !== "none"`, "the list back");
    await evaluate("new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))");
    assert.equal(await evaluate("window.scrollY"), listScroll, "the list scrolled as it was");

    // ---- No session title holds both words: the results open on the first tab that found something; an archived session
    // found opens to be read, with Restore in place of the prompt ----
    await click("#search");
    await type("old parser");
    await waitFor(`document.querySelector('.search-panel ul[aria-label="Conversations"]')`, "the messages, no session holding both words");
    assert.deepEqual(await tabsShown(), ["Sessions0", "Conversations1", "Archived1"]);
    await click("#search-tab-sessions");
    await waitFor('document.querySelector(".search-panel .search-empty")', "what the empty tab says");
    await click("#search-tab-archived");
    await waitFor(`document.querySelector('.search-panel ul[aria-label="Archived"] .search-archived')`, "the archived session");
    await click(".search-archived");
    await waitFor(`location.hash === "#/session/old"`, "the archived session");
    const readOnly = `document.getElementById("composer").dataset.readonly === "1"`;
    await waitFor(`${readOnly} && document.querySelector(".readonly-text").textContent === "This session is archived." && !document.querySelector(".readonly-restore").hidden`, "Restore in place of the prompt");
    assert.equal(await hidden("#prompt"), true, "no prompt to an archived session");
    assert.equal(await evaluate(`document.getElementById("menu-archive").hidden`), true, "the menu does not offer to archive it again");
    assert.equal(await evaluate(`document.getElementById("menu-rename").hidden && document.getElementById("menu-delete").hidden`), true,
      "rename and delete also require a restored session");
    assert.ok(!server.requests.some(request => request.path === "/api/sessions/old/restore"), "opened, not restored");
    await shot("search-archived-session.png");
    await click(".readonly-restore");
    await waitFor(`!(${readOnly}) && getComputedStyle(document.getElementById("prompt")).display !== "none"`, "the prompt, once restored");
    assert.ok(server.requests.some(request => request.path === "/api/sessions/old/restore"));
    assert.ok(server.state.sessions.some(s => s.id === "old"));
    assert.equal(await evaluate(`document.getElementById("menu-archive").hidden`), false, "a restored session can be archived again");
    assert.equal(await evaluate(`document.getElementById("menu-rename").hidden || document.getElementById("menu-delete").hidden`), false,
      "the restored local session can be renamed or deleted");
    await click("#back");
    await waitFor(`!document.querySelector("${bar}").hidden`, "the search again");
    await click(`${bar} .find-bar-close`);

    // ---- Where search is off, the titles are still found, and the phone says so ----
    server.state.searchOff = true;
    await click("#search");
    await type("header");
    await waitFor('document.querySelector(".search-note").textContent.includes("Search is off on this computer")', "search off");
    assert.deepEqual(await shownIds("Sessions"), ["s3"]);
    await type("nothing like it");
    await waitFor('document.querySelector(".search-note").textContent.includes("Nothing found.")', "nothing found");
    assert.equal(await evaluate('document.querySelector(".search-tabs").hidden'), true, "no tabs when nothing is found");
    await type("parser");
    await waitFor(results, "results just before sign-out");
    server.state.cookies.clear();
    server.state.keys.clear();
    await type("parser speed");
    await waitFor(`document.querySelector("${bar}").hidden && document.getElementById("note").textContent.includes("no longer connected")`,
      "revocation closes search and shows the sign-in instructions");
    assert.equal(await evaluate('document.getElementById("search").hidden'), true);
    assert.deepEqual(phone.failures, []);
  } finally { await phone.close(); }
});
