import assert from "node:assert/strict";
import test from "node:test";
import { appendReferencedFiles, attachmentTarget, editReferencedFile } from "./attachmentReferences";
import { createImageDrafts, linkAttachment } from "./promptImages";

function draft(value: string) {
  const owner = createImageDrafts(), key = "test";
  const input = {
    value, selectionStart: value.length, selectionEnd: value.length, isConnected: true, disabled: false,
    replaceRange(start: number, end: number, text: string) {
      const before = this.value;
      this.value = before.slice(0, start) + text + before.slice(end);
      owner.references(key)?.follow(before, this.value, [{ rangeOffset: start, rangeLength: end - start, text }]);
      this.selectionStart = this.selectionEnd = start + text.length;
    },
  };
  const add = (...titles: string[]) => appendReferencedFiles(owner, key, owner.get(key),
    titles.map(title => ({ title, mediaType: "text/plain", base64: "YQ==" })), attachmentTarget(input));
  const edit = (index: number, title: string | null) => editReferencedFile(owner, key, owner.get(key), index, title, input);
  return { owner, key, input, add, edit, titles: () => owner.get(key).map(item => item.title) };
}

test("one insertion replaces the selection, numbers stems across types and keeps file extensions on the chips", () => {
  const { input, add, titles, edit } = draft("Compare these.");
  input.selectionStart = 8; input.selectionEnd = 13;
  assert.ok(add("map.final.png", "MAP.final.pdf", "image-1", "image-1", ".env"));
  assert.deepEqual(titles(), ["map.final.png", "MAP.final-2.pdf", "image-1", "image-2", ".env"]);
  assert.equal(input.value, "Compare `map.final` `MAP.final-2` `image-1` `image-2` `.env`.");
  assert.ok(edit(2, "map.final.txt"));
  assert.equal(titles()[2], "map.final-3.txt");
  assert.equal(input.value, "Compare `map.final` `MAP.final-2` `map.final-3` `image-2` `.env`.");
});

test("a rename follows preceding edits but only changes the generated mention; removal preserves punctuation", () => {
  const { input, add, edit } = draft("Compare `map` with.");
  input.selectionStart = input.selectionEnd = input.value.length - 1;
  assert.ok(add("map.txt"));
  input.replaceRange(0, 0, "Please ");
  assert.ok(edit(0, "new map.pdf"));
  assert.equal(input.value, "Please Compare `map` with `new map`.");
  assert.ok(edit(0, null));
  assert.equal(input.value, "Please Compare `map` with.");
});

test("a manually edited or undone reference does not rebind to unrelated identical code", () => {
  for (const replacement of ["", "`changed`"]) {
    const { input, add, edit } = draft("Already `map`.");
    assert.ok(add("map.md"));
    input.replaceRange(input.value.lastIndexOf("`map`"), input.value.length, replacement);
    const manual = input.value;
    assert.ok(edit(0, "new.md"));
    assert.ok(edit(0, null));
    assert.equal(input.value, manual);
  }
});

test("a link chip with the same title owns no generated mention, and copied drafts track edits independently", () => {
  const { owner, key, add, input, edit } = draft("");
  assert.ok(add("plan"));
  assert.ok(owner.replace(key, owner.get(key), [...owner.get(key), linkAttachment("folder", "plan", "[plan](plan)")]));
  assert.ok(edit(1, null));
  assert.equal(input.value, "`plan`");
  assert.ok(owner.copyToEmpty(key, owner.get(key), "next", () => true));
  assert.ok(edit(0, "todo"));
  assert.equal(input.value, "`todo`");
  assert.equal(owner.references("next")?.start("plan", "`plan`"), 0);
});

test("a batch or rename beyond the prompt limit changes neither chips nor text", () => {
  const { add, input, titles, edit } = draft("a".repeat(32764));
  assert.ok(add("x.md"));
  const full = input.value;
  assert.equal(full.length, 32768);
  assert.equal(edit(0, "longer.md"), false);
  assert.equal(add("y.png"), false);
  assert.equal(input.value, full);
  assert.deepEqual(titles(), ["x.md"]);
});
