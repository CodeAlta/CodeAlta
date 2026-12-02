import assert from "node:assert/strict";
import test from "node:test";
import { fileTabLook } from "../fileTabLook";
import { browserTab } from "../fileTabs";
import { dialogOrigin } from "./BrowserDialog";
import { browserNotice, browserPlace } from "./BrowserTab";

const box = { x: 10, y: 20, width: 300, height: 200 };

test("the view of the tab in front is shown, parked under a cover, and hidden while its page waits in a dialog under one", () => {
  assert.deepEqual(browserPlace(box, false, false), { box, parked: false }, "shown in its place");
  assert.deepEqual(browserPlace(box, true, false), { box, parked: true }, "covered: it keeps drawing out of sight, for its pictures");
  assert.equal(browserPlace(box, true, true), null, "a page in a dialog may draw nothing: its last picture stays");
  assert.deepEqual(browserPlace(box, false, false), { box, parked: false }, "the cover gone, it is shown again");
  assert.equal(browserPlace(null, false, false), null, "no placeholder, no view");
});

test("a reply that is not ok says what kept the browser from doing it, but one that needs no words", () => {
  assert.equal(browserNotice("ok"), null);
  assert.equal(browserNotice("not_found"), null);
  assert.equal(browserNotice("invalid"), "This address cannot be opened. The browser opens http and https addresses.");
  assert.equal(browserNotice("sandboxed"), "A sandboxed session cannot use the built-in browser. Use Chrome, Edge or Firefox.");
  assert.equal(browserNotice("closed"), "The browser is not available right now.");
});

test("the tab of the built-in browser uses the globe icon", () => {
  assert.deepEqual(fileTabLook(browserTab({ id: "s1", title: "Session" })), { icon: "globe", tone: "azure" });
});

test("dialogOrigin uses only the initiating web origin host, else neutral null", () => {
  assert.equal(dialogOrigin("https://sub.example.com:8443/frame"), "sub.example.com:8443");
  assert.equal(dialogOrigin("http://127.0.0.1:5173/"), "127.0.0.1:5173");
  assert.equal(dialogOrigin(null), null);
  assert.equal(dialogOrigin(""), null);
  assert.equal(dialogOrigin("about:blank"), null);
  assert.equal(dialogOrigin("data:text/html,<script>alert(1)</script>"), null);
  assert.equal(dialogOrigin("not a url"), null);
});
