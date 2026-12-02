import assert from "node:assert/strict";
import test from "node:test";
import { parser as gfmParser } from "@lezer/markdown";
import { GFM } from "@lezer/markdown";
import {
  deleteTableColumn,
  deleteTableRow,
  insertTableColumn,
  insertTableRow,
  parseGfmTable,
  serializeGfmTable,
  setTableColumnAlignment,
  splitGfmTableRow,
  updateTableCell,
} from "./tableModel";

test("splitGfmTableRow respects GFM backslash-escaped pipes and backslash parity", () => {
  // Per GFM spec, pipes inside code spans must be escaped as `\|` to stay inside one cell
  const cells = splitGfmTableRow("| `a \\| b` | foo \\| bar | plain |");
  assert.deepEqual(cells, ["`a | b`", "foo | bar", "plain"]);

  // Even number of backslashes before `|` leaves literal backslashes and splits the cell
  const parity = splitGfmTableRow("| path\\\\ | next |");
  assert.deepEqual(parity, ["path\\\\", "next"]);

  // Odd number of backslashes (`\\\|`) keeps `\\` + literal `|`
  const oddParity = splitGfmTableRow("| a\\\\\\|b | c |");
  assert.deepEqual(oddParity, ["a\\\\|b", "c"]);
});

test("parseGfmTable and serializeGfmTable round-trip alignments, pipes, and parse cleanly with Lezer GFM", () => {
  const raw = [
    "| Pair | Ratio | APCA Lc |",
    "| :--- | :---: | ---: |",
    "| ink / surface | 15.3:1 | 96 |",
    "| ink-muted / surface | 7.2:1 | 80 |",
  ].join("\n");

  const parsed = parseGfmTable(raw);
  assert.ok(parsed);
  assert.deepEqual(parsed.headers, ["Pair", "Ratio", "APCA Lc"]);
  assert.deepEqual(parsed.alignments, ["left", "center", "right"]);
  assert.equal(parsed.rows.length, 2);

  const out = serializeGfmTable(parsed);
  const reparsed = parseGfmTable(out);
  assert.deepEqual(reparsed, parsed);

  // Verify serialized output parses as a single Lezer GFM Table node
  const tree = gfmParser.configure(GFM).parse(out);
  let tableCount = 0;
  tree.iterate({
    enter(n) {
      if (n.name === "Table") tableCount++;
    },
  });
  assert.equal(tableCount, 1);
});

test("tableModel row, column, cell, and alignment mutations work immutably", () => {
  const base = parseGfmTable("| A | B |\n| --- | --- |\n| 1 | 2 |")!;
  let next = updateTableCell(base, -1, 0, "Name");
  next = updateTableCell(next, 0, 1, "x | y");
  next = insertTableRow(next, 1);
  next = updateTableCell(next, 1, 0, "Second");
  next = insertTableColumn(next, 2);
  next = setTableColumnAlignment(next, 2, "right");

  assert.deepEqual(next.headers, ["Name", "B", "Column 3"]);
  assert.deepEqual(next.alignments, [null, null, "right"]);
  assert.equal(next.rows.length, 2);
  assert.equal(next.rows[0]![1], "x | y");

  // Re-serialize and re-parse preserves escaped pipe
  const serialized = serializeGfmTable(next);
  assert.ok(serialized.includes("x \\| y"));
  const roundTripped = parseGfmTable(serialized)!;
  assert.equal(roundTripped.rows[0]![1], "x | y");

  // Deleting row & column works cleanly and never deletes the last column
  next = deleteTableRow(next, 0);
  assert.equal(next.rows.length, 1);
  next = deleteTableColumn(next, 2);
  assert.equal(next.headers.length, 2);
  const oneCol = deleteTableColumn(next, 0);
  assert.equal(oneCol.headers.length, 1);
  assert.equal(deleteTableColumn(oneCol, 0).headers.length, 1);
});
