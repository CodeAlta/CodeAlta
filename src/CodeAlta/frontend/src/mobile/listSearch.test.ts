import assert from "node:assert/strict";
import test from "node:test";
import { findTextFor, queryWords, wordRanges } from "./listSearch";

test("the words of a query are its words without their case", () => {
  assert.deepEqual(queryWords("  Fix  the PARSER "), ["fix", "the", "parser"]);
  assert.deepEqual(queryWords("   "), []);
});

test("a snippet marks every place of the words typed, the places that touch as one", () => {
  assert.deepEqual(wordRanges("The parser parses; Parser", ["parser"]), [[4, 10], [19, 25]]);
  assert.deepEqual(wordRanges("parser rewrite", ["parser", "r rewrite"]), [[0, 14]], "places that overlap are one");
  assert.deepEqual(wordRanges("nothing here", ["parser"]), []);
});

test("a message found opens its session on the words typed when it holds them, else on the longest word it holds", () => {
  assert.equal(findTextFor("journal  fingerprint", "…why the journal fingerprint changed…"), "journal fingerprint");
  assert.equal(findTextFor("Journal Fingerprint", "the journal FINGERPRINT"), "Journal Fingerprint", "the case of what was typed");
  assert.equal(findTextFor("fingerprint journal", "the journal of the fingerprint"), "fingerprint", "the words apart: the longest one");
  assert.equal(findTextFor("parsing", "the parser"), "parsing", "a word found by its meaning: what was typed");
});
