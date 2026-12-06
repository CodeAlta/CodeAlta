import assert from "node:assert/strict";
import test from "node:test";
import { messages, translate, locales } from "../localization";
import { createFixtureApi } from "./fixtureApi";
import { fixtureTools, generateFixtureData } from "./fixtureData";
import { filterChipValue, filterChoices, ignoredKinds, unsetFilters } from "./filters";
import { createFormatter, dayOfNumber, etaParts, sentenceCase } from "./format";
import {
  addDays, addMonths, allowedFrequencies, autoFrequency, bucketCount, decodeFrame, defaultFrame, encodeFrame, filterOf, firstDayOfWeek, frameReducer, initialFrame, knownDays,
  localToday, periodText, requestOf, resolveFrequency, resolvePeriod, weekDayIndex, type Frame,
} from "./frame";
import { statisticsContext } from "./canvasContext";
import { assumedBytesPerSecond, canReadMore, historyView, progressOf, readMoreChoices, readingSeconds, skippedToRetry, timeLeft } from "./history";
import { distributionOption, hatchFraction, maskSeries, partsOption, periodOfBrush, ratioSeries, scatterOption, timeAxis, timeSeriesOption, toolDurationOption, treemapOption, unreadBuckets } from "./options";
import { creatorLabel, filterValueLabel, providerNamer, provenanceLabel, scriptKindLabel, scriptLabel, scriptOriginLabel, scriptStatusLabel, senderLabel, skillSourceLabel } from "./labels";
import { QueryStore, joinRanges } from "./queryStore";
import { binSteps, boxStatsOfSteps, mergeSteps, percentileOfSteps, stepsCount } from "./steps";
import type { DistributionStep, SeriesResult, StatisticsStatus } from "./types";
import { mcpParts, combineSeries, depthLabel, mergeRankedTools, mergeToolRows, modelNames, toolName, toolParts } from "./pages/shared";
import { pinRegionalFormat } from "../testRegion";

pinRegionalFormat();

const today = "2026-10-09";
const fmt = createFormatter("en", { credits: amount => `${amount} AI credits`, none: "–" });
const status = (patch: Partial<StatisticsStatus>): StatisticsStatus => ({ state: "done", sessionsTotal: 0, sessionsDone: 0, bytesTotal: 0, bytesDone: 0, skippedCount: 0, skipped: [], pendingFlow: 0, revision: 0, ...patch });

test("Statistics refresh defaults to ten minutes and persists a validated per-tab interval", () => {
  assert.equal(defaultFrame.refreshMinutes, 10);
  for (const minutes of [1, 5, 10, 30, 60]) {
    const changed = frameReducer(defaultFrame, { type: "refresh", minutes });
    assert.equal(decodeFrame(encodeFrame(changed)).refreshMinutes, minutes);
    assert.deepEqual(requestOf(changed, 1), requestOf(defaultFrame, 1), "the refresh preference is not a data query");
  }
  for (const invalid of ["0", "-1", "1.5", "NaN", "999999"]) {
    assert.equal(decodeFrame(`refresh=${invalid}`).refreshMinutes, 10);
  }
  assert.equal(decodeFrame("page=tools").refreshMinutes, 10, "old saved tabs receive the new default");
});

test("periods resolve to local days, and the lengths the bar needs are known", () => {
  assert.deepEqual(resolvePeriod({ kind: "preset", preset: "today" }, today), { from: today, to: today });
  assert.deepEqual(resolvePeriod({ kind: "preset", preset: "7d" }, today), { from: "2026-10-03", to: today });
  assert.deepEqual(resolvePeriod({ kind: "preset", preset: "30d" }, today), { from: "2026-09-10", to: today });
  assert.deepEqual(resolvePeriod({ kind: "preset", preset: "month" }, today), { from: "2026-10-01", to: today });
  assert.deepEqual(resolvePeriod({ kind: "preset", preset: "last-month" }, today), { from: "2026-09-01", to: "2026-09-30" });
  assert.deepEqual(resolvePeriod({ kind: "preset", preset: "year" }, today), { from: "2026-01-01", to: today });
  assert.equal(resolvePeriod({ kind: "preset", preset: "all" }, today), null);
  assert.deepEqual(resolvePeriod({ kind: "custom", from: "2026-02-01", to: "2026-02-28" }, today), { from: "2026-02-01", to: "2026-02-28" });
  assert.equal(knownDays({ kind: "preset", preset: "all" }), null);
  assert.equal(knownDays({ kind: "preset", preset: "last-month" }, today), 30);
  assert.equal(knownDays({ kind: "custom", from: "2026-02-01", to: "2026-02-28" }), 28);
  assert.equal(periodText({ kind: "custom", from: "2026-02-01", to: "2026-02-28" }), "2026-02-01..2026-02-28");
  assert.equal(addMonths("2026-03-31", -1), "2026-02-28", "a month is clamped to its length");
  assert.equal(addDays("2026-12-31", 1), "2027-01-01");
  assert.match(localToday(new Date(2026, 9, 9, 23, 59)), /^2026-10-09$/);
});

test("auto frequency follows the plugin: hours for a day, days to 90, weeks to a year, months beyond", () => {
  assert.equal(autoFrequency(1), "hour");
  assert.equal(autoFrequency(2), "day");
  assert.equal(autoFrequency(90), "day");
  assert.equal(autoFrequency(91), "week");
  assert.equal(autoFrequency(366), "week");
  assert.equal(autoFrequency(367), "month");
  assert.equal(resolveFrequency("auto", 30), "day");
  assert.equal(resolveFrequency("auto", null), "day");
  assert.equal(resolveFrequency("week", 2), "week");
  assert.deepEqual(allowedFrequencies(1), ["hour", "day"]);
  assert.deepEqual(allowedFrequencies(30), ["hour", "day", "week", "month"]);
  assert.deepEqual(allowedFrequencies(400), ["day", "week", "month", "year"]);
  assert.deepEqual(allowedFrequencies(null), ["day", "week", "month", "year"]);
  assert.equal(bucketCount(30, "hour"), 720);
  assert.equal(bucketCount(30, "week"), 6);
});

test("the frame changes by actions, and an action that changes nothing returns the same frame", () => {
  const frame = defaultFrame;
  assert.equal(frameReducer(frame, { type: "page", page: "overview" }), frame);
  assert.equal(frameReducer(frame, { type: "comparison", comparison: "none" }), frame);
  assert.equal(frameReducer(frame, { type: "frequency", frequency: "auto" }), frame);
  assert.equal(frameReducer(frame, { type: "period", period: { kind: "preset", preset: "30d" } }), frame);
  const hourly = frameReducer(frame, { type: "frequency", frequency: "hour" });
  assert.equal(hourly.frequency, "hour");
  assert.equal(frameReducer(hourly, { type: "period", period: { kind: "preset", preset: "year" } }).frequency, "auto", "a frequency that no longer fits the period goes back to auto");
  assert.equal(frameReducer(hourly, { type: "period", period: { kind: "preset", preset: "today" } }).frequency, "hour");
  const filtered = frameReducer(frame, { type: "filter", key: "project", entry: { value: "p1", label: "CodeAlta" } });
  assert.deepEqual(filtered.filters, { project: { value: "p1", label: "CodeAlta" } });
  assert.equal(frameReducer(filtered, { type: "filter", key: "project", entry: { value: "p1", label: "CodeAlta" } }), filtered);
  assert.deepEqual(frameReducer(filtered, { type: "filter", key: "project", entry: null }).filters, {});
  assert.equal(frameReducer(frame, { type: "filter", key: "model", entry: null }), frame);
  assert.deepEqual(frameReducer(frame, { type: "view", view: { unit: "time" } }).view, { stackBy: "provider", unit: "time" });
  assert.equal(frameReducer(filtered, { type: "reset", frame }), frame);
});

test("the frame is a short query string that a reload reads back, and damaged text keeps the defaults", () => {
  const frame: Frame = { ...defaultFrame, page: "cost", period: { kind: "custom", from: "2026-02-01", to: "2026-02-28" }, frequency: "week", comparison: "samePeriodLastYear",
    filters: { project: { value: "proj-1", label: "Code Alta & co" }, origin: { value: "agent" }, toolKind: { value: "shell" } }, view: { stackBy: "model", unit: "time" } };
  const text = encodeFrame(frame);
  assert.ok(text.length < 300);
  assert.deepEqual(decodeFrame(text), frame);
  assert.equal(decodeFrame(null), defaultFrame);
  assert.equal(decodeFrame(""), defaultFrame);
  const damaged = decodeFrame("page=nowhere&period=2026-13..x&freq=sometimes&cmp=big&origin=martian&toolKind=warp&unit=lightyears&stack=none");
  assert.deepEqual(damaged, { ...defaultFrame, filters: {} });
  assert.equal(decodeFrame("page=health").page, "health");
  assert.equal(decodeFrame("period=2026-03-01..2026-02-01").period.kind, "preset", "a range that ends before it starts is refused");
});

test("the request of a page is the frame: period, frequency, comparison, the filters that are set, the first day of the week", () => {
  const frame: Frame = { ...defaultFrame, period: { kind: "preset", preset: "last-month" }, frequency: "week", comparison: "previousPeriod",
    filters: { space: { value: "space-1" }, provider: { value: "claude" }, effort: { value: "high", label: "high" } } };
  assert.deepEqual(requestOf(frame, 1), { period: "last-month", frequency: "week", comparison: "previousPeriod", filter: { space: "space-1", provider: "claude", effort: "high" }, weekStart: "Monday" });
  assert.deepEqual(requestOf(defaultFrame, 0, { limit: 5, comparison: "none" }), { period: "30d", frequency: "auto", comparison: "none", weekStart: "Sunday", limit: 5 });
  assert.deepEqual(filterOf({}), {});
  const opened = initialFrame({ spaceId: "s", spaceName: "Work" });
  assert.deepEqual(opened.filters, { space: { value: "s", label: "Work" } });
  assert.deepEqual(initialFrame({ spaceId: "s", projectId: "p", projectName: "CodeAlta" }).filters, { project: { value: "p", label: "CodeAlta" } }, "a project is narrower than a space");
  assert.ok([0, 1, 6].includes(firstDayOfWeek("en-US")) && [0, 1, 6].includes(firstDayOfWeek("not a locale")));
});

test("the first day of the week is the one the plugin names, read from the name the host writes", () => {
  assert.equal(weekDayIndex("Sunday"), 0);
  assert.equal(weekDayIndex("monday"), 1);
  assert.equal(weekDayIndex("Saturday"), 6);
  assert.equal(weekDayIndex("Someday"), undefined);
  assert.equal(weekDayIndex(undefined), undefined);
  const alta = { context: { pluginKey: "builtin:statistics", canvasId: "statistics", instanceId: "i", spaceId: null, projectId: null, sessionId: null, key: null, input: null }, host: { openSession: () => { } } } as unknown as Parameters<typeof statisticsContext>[0];
  const directory = { spaces: [], projects: [] };
  assert.equal(statisticsContext(alta, true, { ...directory, weekStart: "Saturday" }).weekStart, 6);
  assert.equal(statisticsContext(alta, true, directory).weekStart, undefined, "a plugin that names none leaves the week of the language of the window");
  assert.equal(statisticsContext(alta, true, null).weekStart, undefined);
});

test("numbers, durations, costs and dates are written as the locale writes them", () => {
  assert.equal(fmt.duration(850), "850 ms");
  assert.equal(fmt.duration(4200), "4.2 s");
  assert.equal(fmt.duration(42_000), "42 s");
  assert.equal(fmt.duration(252_000), "4 min 12 s");
  assert.equal(fmt.duration(59_600), "1 min 00 s", "seconds round up into the minute");
  assert.equal(fmt.duration(3_900_000), "1 h 05");
  assert.equal(fmt.duration(Number.NaN), "–");
  assert.equal(fmt.compact(1_200_000), "1.2M");
  assert.equal(fmt.compact(950), "950");
  assert.equal(fmt.compact(12_300), "12.3K");
  assert.equal(fmt.bytes(1536), "1.5 KB");
  assert.equal(fmt.percent(0.425), "43%");
  assert.equal(fmt.percent(0.035), "3.5%");
  assert.equal(fmt.cost("usd", 1511.44), "$1,511.44");
  assert.equal(fmt.cost("AI credits", 8952), "8,952 AI credits");
  assert.equal(fmt.costShort("AI credits", 8952), "8,952");
  assert.equal(fmt.costShort("AI credits", 0.560457), "0.56", "a few credits are not rounded to a whole one");
  assert.equal(fmt.costShort("AI credits", 42.4), "42.4");
  assert.equal(fmt.costShort("usd", 1511.44), "$1,511");
  assert.equal(fmt.day("2026-04-20"), "Apr 20");
  assert.equal(fmt.range("2026-09-10", "2026-10-09"), "Sep 10 – Oct 9, 2026");
  assert.equal(fmt.range("2025-12-30", "2026-01-02"), "Dec 30, 2025 – Jan 2, 2026");
  const afternoon = { index: 0, start: "2026-10-09T14:00", label: "" };
  assert.equal(fmt.bucket(afternoon, "hour"), "2:00 PM");
  assert.equal(fmt.bucketLong(afternoon, "hour"), "Oct 9, 2026 2:00 PM");
  assert.equal(fmt.bucket({ index: 0, start: "2026-10-01T00:00", label: "" }, "month"), "Oct");
  assert.equal(fmt.value("ratio", 0.5), "50%");
  assert.equal(fmt.value("tokens", 2_100_000_000), "2.1B");
  const french = createFormatter("fr", { credits: amount => `${amount} crédits`, none: "–" });
  assert.equal(french.number(1204).replace(/\s/g, " "), "1 204");
  assert.equal(french.dayLong("2026-04-20"), "20 avr. 2026");
  assert.equal(french.bucket(afternoon, "hour"), "14:00");
  assert.equal(dayOfNumber(20260714), "2026-07-14");
  assert.equal(sentenceCase("about 40 seconds left.", "en"), "About 40 seconds left.");
  assert.equal(sentenceCase("", "en"), "");
  assert.deepEqual(etaParts(40), { unit: "second", count: 40 });
  assert.deepEqual(etaParts(3), { unit: "second", count: 5 });
  assert.deepEqual(etaParts(250), { unit: "minute", count: 4 });
  assert.deepEqual(etaParts(7300), { unit: "hour", count: 2 });
});

const series = (values: number[][], previous?: number[][]): SeriesResult => ({
  query: { period: "7d", from: "2026-10-03", to: "2026-10-09", frequency: "day", timeZone: "UTC", ...(previous ? { compareFrom: "2026-09-26", compareTo: "2026-10-02" } : {}),
    coverage: { complete: true, historyState: "done" }, ignoredFilters: [], notes: [] },
  metric: "tokens", unit: "tokens", group: "provider",
  buckets: Array.from({ length: 7 }, (_, index) => ({ index, start: `${addDays("2026-10-03", index)}T00:00`, label: "" })),
  series: values.map((line, index) => ({ key: `k${index}`, label: `Line ${index}`, values: line, ...(previous ? { previous: previous[index] } : {}), total: line.reduce((a, b) => a + b, 0), ...(previous ? { previousTotal: previous[index].reduce((a, b) => a + b, 0) } : {}) })),
});

test("a time chart stacks its lines, adds one dashed line for the compared period, and keeps the table and the plot box", () => {
  const result = series([[1, 2, 3, 4, 5, 6, 7], [2, 2, 2, 2, 2, 2, 2]], [[1, 1, 1, 1, 1, 1, 1], [1, 1, 1, 1, 1, 1, 1]]);
  const built = timeSeriesOption({ result, kind: "bar", fmt, color: (_, index) => `#00000${index}`, previousName: "Previous period", otherName: "Other", muted: "#888888", brush: true });
  const lines = built.option.series as { name: string; type: string; stack?: string; data: number[]; color: string }[];
  assert.deepEqual(lines.map(line => line.name), ["Line 0", "Line 1", "Previous period"]);
  assert.deepEqual(lines.map(line => line.type), ["bar", "bar", "line"]);
  assert.equal(lines[0].stack, "total");
  assert.equal(lines[2].stack, undefined);
  assert.deepEqual(lines[2].data, [2, 2, 2, 2, 2, 2, 2]);
  assert.equal(lines[0].color, "#000000");
  assert.deepEqual((built.option.legend as { data: string[] }).data, ["Line 0", "Line 1", "Previous period"]);
  assert.equal(built.plot.bottom, 58, "room for the brush under the plot");
  assert.equal(built.boundaryGap, true);
  assert.deepEqual(built.table.columns, ["", "Line 0", "Line 1", "Previous period"]);
  assert.equal(built.table.rows.length, 7);
  assert.ok(Array.isArray((built.option as { dataZoom?: unknown[] }).dataZoom));
  const one = timeSeriesOption({ result: series([[1, 2, 3, 4, 5, 6, 7]]), kind: "line", fmt, color: () => "#111111", previousName: "p", otherName: "o", muted: "#888" });
  assert.equal(one.option.legend, undefined, "one line needs no legend");
  assert.equal(one.boundaryGap, false);
  assert.equal(one.plot.bottom, 30);
  assert.equal((one.option.series as { stack?: string }[])[0].stack, undefined, "lines never stack");
  const gaps = ratioSeries(series([[1, 2, 3, 0, 5, 6, 7]]), series([[2, 4, 0, 0, 10, 6, 7]]));
  assert.equal(gaps.unit, "ratio");
  assert.equal(gaps.series[0].values[0], 0.5);
  assert.ok(Number.isNaN(gaps.series[0].values[2]), "no input is a gap, not a zero");
  const drawn = timeSeriesOption({ result: gaps, kind: "line", fmt, color: () => "#111", previousName: "p", otherName: "o", muted: "#888" });
  assert.equal((drawn.option.series as { data: (number | null)[] }[])[0].data[2], null);
  const folded = timeSeriesOption({ result: { ...series([[1, 1, 1, 1, 1, 1, 1]]), series: [{ key: "other", label: "other", values: [1, 1, 1, 1, 1, 1, 1], total: 7 }] }, kind: "bar", fmt, color: () => "#111", previousName: "p", otherName: "Other", muted: "#888" });
  assert.equal((folded.option.series as { name: string; color: string }[])[0].name, "Other");
  assert.equal((folded.option.series as { name: string; color: string }[])[0].color, "#888", "other is muted");
});

test("what is not read yet is the first buckets before the day the numbers are complete from", () => {
  const buckets = series([[1, 2, 3, 4, 5, 6, 7]]).buckets;
  assert.equal(unreadBuckets(buckets, { complete: true, historyState: "done" }), 0);
  assert.equal(unreadBuckets(buckets, { complete: false, historyState: "reading", completeFrom: "2026-10-06" }), 3);
  assert.equal(unreadBuckets(buckets, { complete: false, historyState: "reading", completeFrom: "2026-10-03" }), 0);
  assert.equal(unreadBuckets(buckets, { complete: false, historyState: "needs-choice" }), 7, "nothing is read before the choice");
  assert.equal(unreadBuckets(buckets, { complete: false, historyState: "paused" }), 0, "no day to hatch from");
  assert.equal(hatchFraction(3, 7, true), 3 / 7);
  assert.equal(hatchFraction(3, 7, false), 0.5);
  assert.equal(hatchFraction(0, 7, true), 0);
  assert.equal(hatchFraction(9, 7, true), 1);
});

test("a brush on a time chart is the days its first and last bucket cover", () => {
  const result = series([[1, 2, 3, 4, 5, 6, 7]]);
  assert.equal(periodOfBrush(result, 0, 100), null, "the whole period is no change");
  assert.equal(periodOfBrush(result, 0, 50), "2026-10-03..2026-10-06");
  assert.equal(periodOfBrush(result, 50, 100), "2026-10-06..2026-10-09");
  assert.equal(periodOfBrush(result, 100 / 6, 100 / 6), "2026-10-04..2026-10-04");
  assert.equal(periodOfBrush({ ...result, buckets: [] }, 0, 50), null);
  const weekly: SeriesResult = { ...result, query: { ...result.query, frequency: "week", from: "2026-09-28", to: "2026-10-18" }, buckets: [0, 1, 2].map(index => ({ index, start: `${addDays("2026-09-28", index * 7)}T00:00`, label: "" })) };
  assert.equal(periodOfBrush(weekly, 0, 50), "2026-09-28..2026-10-11", "a week bucket ends the day before the next one starts");
  assert.equal(periodOfBrush(weekly, 50, 100), "2026-10-05..2026-10-18", "the last bucket ends with the period");
});

const steps: DistributionStep[] = [{ lower: 1000, upper: 1190, count: 10 }, { lower: 1190, upper: 1416, count: 30 }, { lower: 1416, upper: 1685, count: 40 }, { lower: 1685, count: 20 }];

test("steps give percentiles inside a step, bins that keep every value, and the box of a tool", () => {
  assert.equal(stepsCount(steps), 100);
  assert.equal(percentileOfSteps([], 0.5), undefined);
  const median = percentileOfSteps(steps, 0.5)!;
  assert.ok(median > 1190 && median < 1685, String(median));
  assert.ok(percentileOfSteps(steps, 0.9)! > median);
  assert.equal(percentileOfSteps(steps, 0)!, 1000);
  for (const maxBins of [1, 2, 3, 24]) {
    const bins = binSteps(steps, maxBins);
    assert.equal(bins.reduce((total, bin) => total + bin.count, 0), 100, `every value is in a bin of ${maxBins}`);
    assert.ok(bins.length <= maxBins);
  }
  const box = boxStatsOfSteps(steps)!;
  assert.ok(box.min <= box.q1 && box.q1 <= box.median && box.median <= box.q3 && box.q3 <= box.p90 && box.p90 <= box.max);
  assert.equal(boxStatsOfSteps([]), null);
  const built = distributionOption({ result: { query: series([[1]]).query, measure: "run-duration", unit: "ms", count: 100, p50: median, p90: 1650, steps }, fmt, name: "Runs", medianName: "Median", p90Name: "90th percentile" });
  const marks = ((built.option.series as { markLine?: { data: { name: string; xAxis: number }[] } }[])[0].markLine)!.data;
  assert.deepEqual(marks.map(mark => mark.name), ["Median", "90th percentile"]);
  assert.ok(marks[1].xAxis >= marks[0].xAxis);
  assert.equal(built.table.rows.reduce((total, row) => total + (row[1] as number), 0), 100);
});

test("the store keeps results by question, marks the days that changed, and forgets the least used", () => {
  const store = new QueryStore(3);
  const result = (from: string, to: string) => ({ query: { from, to } });
  store.set("a", result("2026-10-01", "2026-10-09"));
  store.set("b", result("2026-08-01", "2026-08-31"));
  store.set("c", { query: { from: "2026-09-01", to: "2026-09-30", compareFrom: "2026-08-01", compareTo: "2026-08-31" } });
  let notified = 0;
  store.subscribe(() => notified++);
  assert.equal(store.invalidate({ from: 20261008, to: 20261009 }), 1);
  assert.equal(store.get("a")!.stale, true);
  assert.equal(store.get("b")!.stale, false);
  assert.equal(notified, 1);
  assert.equal(store.invalidate({ from: 20260815, to: 20260815 }), 2, "a period compared with the days that changed is stale too");
  assert.equal(store.invalidate({ from: 19990101, to: 19990102 }), 0);
  assert.equal(notified, 2, "nobody is told when nothing was marked");
  store.set("d", result("2026-10-09", "2026-10-09"));
  assert.equal(store.size, 3);
  assert.equal(store.get("c"), undefined, "the one used least recently went");
  // A read that began before a change that touches it ends stale.
  const started = store.epoch;
  store.invalidate({ from: 20261009, to: 20261009 });
  store.set("e", result("2026-10-01", "2026-10-09"), started);
  assert.equal(store.get("e")!.stale, true);
  store.set("f", result("2026-10-01", "2026-10-09"));
  assert.equal(store.get("f")!.stale, false);
  assert.equal(store.invalidate(null) >= 1, true, "null is every day");
  store.clear();
  assert.equal(store.size, 0);
  assert.deepEqual(joinRanges(undefined, { from: 2, to: 3 }), { from: 2, to: 3 });
  assert.deepEqual(joinRanges({ from: 2, to: 3 }, { from: 1, to: 2 }), { from: 1, to: 3 });
  assert.equal(joinRanges({ from: 2, to: 3 }, null), null);
});

test("scoped All-time answers become stale beyond their returned lifetime, including in-flight answers", () => {
  const store = new QueryStore();
  const all = { query: { period: " ALL ", from: "2026-10-09", to: "2026-10-09" } };
  const fixed = { query: { ...all.query, period: "2026-10-09..2026-10-09" } };
  store.set("all", all);
  store.set("fixed", fixed);
  assert.equal(store.invalidate({ from: 20261010, to: 20261010 }, true), 1);
  assert.equal(store.get("all")!.stale, true, "new facts or a new descendant can extend the session lifetime");
  assert.equal(store.get("fixed")!.stale, false, "a fixed period still matches only its days");

  const started = store.epoch;
  store.invalidate({ from: 20261008, to: 20261008 }, true);
  store.set("late", all, started);
  store.set("late-fixed", fixed, started);
  assert.equal(store.get("late")!.stale, true, "an earlier imported day also extends the lifetime, even during a read");
  assert.equal(store.get("late-fixed")!.stale, false);
  store.set("fresh", all);
  assert.equal(store.get("fresh")!.stale, false, "a read started after the change is fresh");

  const unrestricted = new QueryStore();
  unrestricted.set("all", all);
  assert.equal(unrestricted.invalidate({ from: 20261010, to: 20261010 }), 0, "unrestricted canvases keep day-range matching");
  assert.equal(unrestricted.get("all")!.stale, false);
  const unrestrictedStart = unrestricted.epoch;
  unrestricted.invalidate({ from: 20261008, to: 20261008 });
  unrestricted.set("late", all, unrestrictedStart);
  assert.equal(unrestricted.get("late")!.stale, false, "in-flight matching keeps the same scope policy");
  assert.equal(unrestricted.invalidate(null), 2, "a full invalidation still touches every result");
});

test("the history bar and the first-time card follow the status", () => {
  assert.equal(historyView(null), "starting");
  assert.equal(historyView(status({ state: "needsChoice" })), "choice");
  assert.equal(historyView(status({ state: "reading" })), "reading");
  assert.equal(historyView(status({ state: "paused" })), "paused");
  assert.equal(historyView(status({ state: "stoppedHere" })), "stopped");
  assert.equal(historyView(status({ state: "failed", error: "x" })), "failed");
  assert.equal(historyView(status({ state: "done" })), "none");
  assert.equal(historyView(status({ state: "done", skippedCount: 3 })), "skipped");
  // A stopped history keeps its sentence, and offers its skipped sessions beside it.
  assert.equal(historyView(status({ state: "stoppedHere", skippedCount: 3 })), "stopped");
  assert.equal(skippedToRetry(status({ state: "stoppedHere", skippedCount: 3 })), 3);
  assert.equal(skippedToRetry(status({ state: "done", skippedCount: 2 })), 2);
  assert.equal(skippedToRetry(status({ state: "stoppedHere" })), 0);
  assert.equal(skippedToRetry(status({ state: "reading", skippedCount: 3 })), 0, "the list is still being made");
  assert.equal(skippedToRetry(null), 0);
  assert.equal(progressOf(status({ sessionsTotal: 906, sessionsDone: 312 })).toFixed(3), "0.344");
  assert.equal(progressOf(status({ state: "reading", sessionsTotal: 0 })), 0);
  assert.equal(progressOf(status({ state: "done", sessionsTotal: 0 })), 1);
  assert.deepEqual(timeLeft(status({ etaSeconds: 40 })), { unit: "second", count: 40 });
  assert.equal(timeLeft(status({})), null);
  assert.equal(readingSeconds(assumedBytesPerSecond * 30), 30);
  assert.equal(readingSeconds(100, 10), 10);
  assert.deepEqual(readMoreChoices(status({ choice: "all" })), []);
  assert.deepEqual(readMoreChoices(status({ choice: "all", state: "stoppedHere" })), [{ kind: "all" }]);
  assert.deepEqual(readMoreChoices(status({ choice: "days:90" })).map(choice => choice.kind === "days" ? choice.days : choice.kind), [180, 365, "all"]);
  assert.deepEqual(readMoreChoices(status({ choice: "from-today" })).map(choice => choice.kind === "days" ? choice.days : choice.kind), [30, 90, 180, 365, "all"]);
  assert.deepEqual(readMoreChoices(status({})), []);
  assert.equal(canReadMore(status({ choice: "days:30", state: "done" })), true);
  assert.equal(canReadMore(status({ choice: "days:30", state: "reading" })), false);
});

test("filters list the values the plugin knows, and a chip knows when its filter does not apply", async () => {
  const api = createFixtureApi({ sessionCount: 120 });
  const models = await api.models({ period: "all", limit: 500 });
  const projects = await api.projects({ period: "all", limit: 500 });
  const sources = { models, projects, spaces: [{ id: "space-work", name: "Work" }], word: (_key: string, value: string) => value.toUpperCase(), provider: providerNamer([{ key: "claude-code", name: "Claude Code" }]) };
  assert.ok(filterChoices("project", sources).some(choice => choice.label === "CodeAlta"));
  // A provider is offered under the name the window shows it with, and filters on its key.
  assert.deepEqual(filterChoices("provider", sources).find(choice => choice.value === "claude-code"), { value: "claude-code", label: "Claude Code" });
  assert.ok(filterChoices("provider", sources).some(choice => choice.value === "codex" && choice.label === "codex"));
  assert.ok(filterChoices("model", sources).some(choice => choice.detail === "Claude Code"));
  assert.deepEqual(filterChoices("project", sources).map(choice => choice.label), [...filterChoices("project", sources).map(choice => choice.label)].sort((a, b) => a.localeCompare(b)));
  assert.ok(filterChoices("provider", sources).every((choice, index, all) => all.findIndex(other => other.value === choice.value) === index));
  assert.ok(filterChoices("model", sources).every(choice => choice.detail));
  assert.deepEqual(filterChoices("effort", sources).map(choice => choice.value).sort(), ["high", "low", "medium"]);
  assert.deepEqual(filterChoices("origin", sources).map(choice => choice.label), ["YOU", "AGENT", "AUTOMATION", "REMINDER"]);
  assert.equal(filterChoices("toolKind", sources).length, 9);
  assert.deepEqual(filterChoices("space", sources), [{ value: "space-work", label: "Work" }]);
  assert.deepEqual(filterChoices("model", { ...sources, models: null }), []);
  assert.deepEqual([...ignoredKinds(["origin", "nonsense", "model"])].sort(), ["model", "origin"]);
  assert.equal(unsetFilters({ project: { value: "p" } }).includes("project"), false);
  assert.equal(unsetFilters({}).length, 7);
});

test("the fixture API answers like the plugin: filters narrow, a comparison adds its line, a half-read history is not complete", async () => {
  const api = createFixtureApi({ sessionCount: 300 });
  const all = await api.summary({ period: "30d" });
  const tile = (result: typeof all, id: string) => result.tiles.find(item => item.id === id)!;
  assert.equal(all.query.from, "2026-09-10");
  assert.equal(all.query.frequency, "day");
  assert.equal(all.buckets.length, 30);
  assert.equal(tile(all, "runs").spark.length, 30);
  assert.equal(Math.round(tile(all, "runs").spark.reduce((a, b) => a + b, 0)), tile(all, "runs").value);
  const claude = await api.summary({ period: "30d", filter: { provider: "claude-code" } });
  assert.ok(tile(claude, "runs").value < tile(all, "runs").value);
  assert.ok(claude.costs.every(cost => cost.unit === "usd"), "only Claude reports dollars");
  const byProvider = await api.series({ period: "30d" }, "runs", "provider");
  assert.equal(Math.round(byProvider.series.reduce((total, line) => total + line.total, 0)), tile(all, "runs").value, "a series cut by a group adds up to the series without it");
  const compared = await api.series({ period: "7d", comparison: "previousPeriod" }, "tokens", null);
  assert.equal(compared.series[0].previous!.length, compared.series[0].values.length);
  assert.equal(compared.query.compareFrom, "2026-09-26");
  const hours = await api.series({ period: "today", frequency: "auto" }, "runs", null);
  assert.equal(hours.query.frequency, "hour");
  assert.equal(hours.buckets.length, 24);
  const ignored = await api.series({ period: "7d", filter: { origin: "you" } }, "tokens", null);
  assert.deepEqual(ignored.query.ignoredFilters, ["origin"], "the origin of a prompt does not filter tokens");
  assert.deepEqual((await api.series({ period: "7d", filter: { origin: "you" } }, "prompts", null)).query.ignoredFilters, []);
  await assert.rejects(api.series({ period: "7d" }, "nonsense", null), /not a metric/);
  await assert.rejects(api.summary({ period: "banana" }), /not a period/);
  const same = createFixtureApi({ sessionCount: 300 });
  assert.deepEqual((await same.summary({ period: "30d" })).tiles.map(item => item.value), all.tiles.map(item => item.value), "the same seed gives the same numbers");
  const calendar = await api.calendar({ period: "365d", frequency: "day" });
  assert.ok(calendar.days.length > 100 && calendar.maxActiveMs > 0);
  const week = await api.weekHour({ period: "90d", weekStart: "Monday" });
  assert.equal(week.weekdays[0], "Monday");
  assert.equal(week.activeMs.length, 7);
  const sessions = await api.sessions({ period: "30d", limit: 5 }, "tokens");
  assert.equal(sessions.rows.length, 5);
  assert.ok(sessions.rows[0].tokens >= sessions.rows[1].tokens);
  const detail = await api.session(sessions.rows[0].sessionId.slice(0, 12), true);
  assert.equal(detail.session.sessionId, sessions.rows[0].sessionId);
  const distribution = await api.distribution({ period: "30d" }, "run-duration", null);
  assert.equal(distribution.count, stepsCount(distribution.steps));
  assert.ok(distribution.p90! > distribution.p50!);

  const first = createFixtureApi({ scenario: "first-time", sessionCount: 120 });
  assert.equal((await first.status()).state, "needsChoice");
  const empty = await first.summary({ period: "2026-09-01..2026-10-08" });
  assert.equal(empty.query.coverage.complete, false);
  assert.equal(empty.query.coverage.historyState, "needs-choice");
  assert.equal(empty.tiles.find(item => item.id === "runs")!.value, 0, "nothing is read before the choice");
  const events: string[] = [];
  const stop = first.subscribe(event => events.push(event.kind === "status" ? event.status.state : "data"));
  await first.chooseHistory({ kind: "all" });
  const reading = await first.summary({ period: "all" });
  assert.equal(reading.query.coverage.historyState, "reading");
  first.control.advance(60);
  assert.equal((await first.status()).state, "reading");
  first.control.advance(10_000);
  assert.equal((await first.status()).state, "done");
  const done = await first.summary({ period: "all" });
  assert.equal(done.query.coverage.complete, true);
  assert.ok(done.tiles.find(item => item.id === "runs")!.value > 0);
  stop();
  assert.equal(first.control.listenerCount(), 0);
  assert.ok(events.includes("reading") && events.includes("data") && events.includes("done"));

  const partial = createFixtureApi({ scenario: "reading", sessionCount: 120 });
  const half = await partial.series({ period: "year" }, "runs", null);
  assert.equal(half.query.coverage.complete, false);
  assert.equal(half.query.coverage.completeFrom, "2026-07-14");
  assert.equal(unreadBuckets(half.buckets, half.query.coverage) > 0, true);

  const failing = createFixtureApi({ sessionCount: 120 });
  failing.control.failNext("summary", "No database.");
  await assert.rejects(failing.summary({ period: "7d" }), /No database/);
  assert.ok(await failing.summary({ period: "7d" }), "only the next call fails");
  const controller = new AbortController();
  controller.abort();
  await assert.rejects(failing.summary({ period: "7d" }, controller.signal), { name: "AbortError" });
});

test("pages combine several results into one chart and read the names of MCP tools", () => {
  const first = series([[1, 2, 3, 4, 5, 6, 7]]), second = series([[2, 2, 2, 2, 2, 2, 2]]);
  const merged = combineSeries([{ result: first, key: "added", label: "Added" }, { result: second, key: "removed", label: "Removed", negate: true }], "lines")!;
  assert.deepEqual(merged.series.map(line => line.label), ["Added", "Removed"]);
  assert.deepEqual(merged.series[1].values, [-2, -2, -2, -2, -2, -2, -2]);
  assert.equal(merged.series[1].total, -14);
  assert.equal(combineSeries([], "x"), null);
  assert.deepEqual(mcpParts("mcp__github__issue_read"), { server: "github", tool: "issue_read" });
  assert.equal(mcpParts("read_file"), null);
});

test("a tool is named as people know it, whatever the plugin keys it by", () => {
  // The plugin keys a tool by the kind of activity and its name, every shell tool by `shell`, and a tool of an MCP server keeps its long name.
  assert.equal(toolName("ToolCall:read_file"), "read_file");
  assert.equal(toolName("shell"), "shell");
  assert.equal(toolName("Skill:alta"), "alta");
  assert.equal(toolName("WebSearch:WebSearch"), "WebSearch");
  assert.equal(toolName("ToolCall:mcp__github__issue_read"), "issue_read (github)");
  assert.equal(toolName("McpToolCall:mcp__codealta_dev__take_screenshot"), "take_screenshot (codealta_dev)");
  assert.equal(toolName("read_file"), "read_file", "a name without a kind is itself");
  assert.equal(toolName("functions:exec"), "functions:exec", "a colon in a name is not a kind of activity");
  assert.equal(toolName("ToolCall:"), "ToolCall:");
  assert.deepEqual(toolParts("ToolCall:mcp__github__issue_read"), { name: "issue_read", server: "github" });
  assert.deepEqual(toolParts("ToolCall:grep"), { name: "grep", server: null });
});

test("a provider is named as the window names it, and one the window does not know keeps its key", () => {
  const name = providerNamer([{ key: "claude-code", name: "Claude Code" }, { key: "codex", name: "Codex" }, { key: "blank", name: " " }]);
  assert.equal(name("claude-code"), "Claude Code");
  assert.equal(name("Codex"), "Codex", "keys are compared without their case");
  assert.equal(name("alibaba-token-plan"), "alibaba-token-plan");
  assert.equal(name("blank"), "blank");
  assert.equal(providerNamer(undefined)("codex"), "codex");
  const directory = { spaces: [], projects: [], providers: [{ key: "codex", name: "Codex" }] };
  const context = statisticsContext({ context: { instanceId: "i", spaceId: null, key: null, input: null }, host: { openSession: () => { } } } as never, true, directory);
  assert.deepEqual(context.providers, [{ key: "codex", name: "Codex" }]);
});

test("the durations of the tools are drawn on an axis whose labels never run into each other", () => {
  const box = { count: 12, min: 1, q1: 20, median: 300, q3: 4_000, max: 9_000_000, p90: 60_000 };
  const option = toolDurationOption([{ name: "shell", stats: box }, { name: "read_file", stats: box }], { fmt, name: "Duration", p90Name: "90th percentile" }) as any;
  assert.equal(option.xAxis.type, "log");
  assert.equal(option.xAxis.axisLabel.hideOverlap, true);
  // A mark of the axis is a round duration: written short, in one unit.
  assert.deepEqual([1, 10, 100, 1_000, 10_000, 100_000, 1_000_000, 10_000_000].map(value => option.xAxis.axisLabel.formatter(value)), ["1 ms", "10 ms", "100 ms", "1 s", "10 s", "100 s", "17 min", "2.8 h"]);
  assert.deepEqual(option.yAxis.data, ["shell", "read_file"]);
  assert.equal(option.tooltip.valueFormatter(100_000), fmt.duration(100_000), "the tooltip keeps the whole duration");
});

test("the marks of an axis are short: round durations in one unit, whole dollars without cents", () => {
  assert.deepEqual([0.5, 1, 250, 1_000, 1_500, 90_000, 120_000, 6_000_000, 7_200_000, 36_000_000].map(value => fmt.durationMark(value)),
    ["0.5 ms", "1 ms", "250 ms", "1 s", "1.5 s", "90 s", "2 min", "100 min", "2 h", "10 h"]);
  assert.equal(fmt.durationMark(Number.NaN), "–");
  assert.deepEqual([0, 0.5, 20, 200, 1_400].map(value => fmt.axis("usd", value)), ["$0.00", "$0.50", "$20.00", "$200", "$1,400"]);
  // The time a prompt takes is on a logarithmic axis too: its marks are the round ones.
  const scatter = scatterOption([[10, 1_000], [200, 100_000]], "Runs", "Words", "Time", fmt, "ms").option as any;
  assert.deepEqual([1_000, 100_000, 1_000_000].map(value => scatter.yAxis.axisLabel.formatter(value)), ["1 s", "100 s", "17 min"]);
  assert.equal(scatterOption([[10, 5]], "Runs", "Words", "Calls", fmt, "count").option.yAxis instanceof Object, true);
  assert.equal((scatterOption([[10, 5]], "Runs", "Words", "Calls", fmt, "count").option as any).yAxis.axisLabel.formatter(1_500), "1.5K");
});

test("the median and the 90th percentile of a histogram are written inside the chart, never one over the other", () => {
  const steps = (counts: readonly number[]): DistributionStep[] => counts.map((count, index) => ({ lower: 2 ** index, upper: 2 ** (index + 1), count }));
  const marksOf = (result: Parameters<typeof distributionOption>[0]["result"]) => {
    const option = distributionOption({ result, fmt, name: "Runs", medianName: "Median", p90Name: "90th percentile" }).option as any;
    return { top: option.grid.top as number, marks: (option.series[0].markLine?.data ?? []).map((mark: any) => ({ name: mark.name, at: mark.xAxis, align: mark.label.align, distance: mark.label.distance })) };
  };
  const base = { query: {} as never, measure: "run-cost", unit: "count" };
  // In the middle: the median is written to the left of its line and the 90th percentile to the right of its own, on one row.
  const middle = marksOf({ ...base, count: 100, p50: 2 ** 3.5, p90: 2 ** 5.5, steps: steps([5, 10, 15, 20, 20, 15, 5, 4, 3, 3]) });
  assert.deepEqual(middle.marks.map((mark: any) => [mark.name, mark.align]), [["Median", "right"], ["90th percentile", "left"]]);
  assert.equal(new Set(middle.marks.map((mark: any) => mark.distance)).size, 1);
  // The 90th percentile near the right edge is written to the left of its line, and above the median when the two are close.
  const right = marksOf({ ...base, count: 100, p50: 2 ** 6.5, p90: 2 ** 8.5, steps: steps([3, 3, 4, 5, 10, 15, 20, 20, 15, 5]) });
  assert.deepEqual(right.marks.map((mark: any) => [mark.name, mark.align]), [["Median", "right"], ["90th percentile", "right"]]);
  assert.notEqual(right.marks[0].distance, right.marks[1].distance, "two rows");
  assert.ok(right.top > middle.top, "the plot leaves room for the second row");
  // The median near the left edge is written to the right of its line.
  const left = marksOf({ ...base, count: 100, p50: 2 ** 1.5, p90: 2 ** 2.5, steps: steps([20, 30, 25, 10, 5, 4, 3, 1, 1, 1]) });
  assert.deepEqual(left.marks.map((mark: any) => [mark.name, mark.align]), [["Median", "left"], ["90th percentile", "left"]]);
  assert.notEqual(left.marks[0].distance, left.marks[1].distance);
  // Far apart, each on its side of the chart: one row is enough.
  const apart = marksOf({ ...base, count: 100, p50: 2 ** 1.5, p90: 2 ** 8.5, steps: steps([20, 30, 5, 5, 5, 5, 5, 5, 15, 5]) });
  assert.deepEqual(apart.marks.map((mark: any) => [mark.name, mark.align]), [["Median", "left"], ["90th percentile", "right"]]);
  assert.equal(new Set(apart.marks.map((mark: any) => mark.distance)).size, 1);
});

test("a treemap names the cells that have room for a name, and keeps every name in its table", () => {
  const built = treemapOption([{ name: "Shell", value: 9_600, children: [{ name: "shell", value: 9_600 }] }, { name: "Files", value: 400, children: [{ name: "read_file", value: 300 }, { name: "apply_patch", value: 100 }] }],
    "Time", fmt, "ms", () => "#000");
  const cells = (built.option as any).series[0].data.flatMap((item: any) => item.children) as { name: string; label?: { show: boolean } }[];
  assert.deepEqual(cells.map(cell => [cell.name, cell.label?.show ?? true]), [["shell", true], ["read_file", true], ["apply_patch", false]]);
  assert.deepEqual(built.table.rows.map(row => row[0]), ["Shell", "Shell / shell", "Files", "Files / read_file", "Files / apply_patch"]);
});

test("the chip of a provider filter reads the name the window has now, whatever label the filter was set with", () => {
  const word = (_key: string, value: string) => value === "agent" ? "An agent" : value;
  const before = { word, provider: providerNamer(undefined) }, after = { word, provider: providerNamer([{ key: "claude-code", name: "Claude Code" }]) };
  // Set from a legend before the names of the providers arrived: the key was all there was.
  const early = { value: "claude-code", label: "claude-code" };
  assert.equal(filterChipValue("provider", early, before), "claude-code");
  assert.equal(filterChipValue("provider", early, after), "Claude Code", "the chip follows the names when they arrive");
  assert.equal(filterChipValue("provider", { value: "claude-code", label: "An old name" }, after), "Claude Code");
  assert.equal(filterChipValue("provider", { value: "gone" }, after), "gone");
  assert.equal(filterChipValue("project", { value: "p1", label: "CodeAlta" }, after), "CodeAlta");
  assert.equal(filterChipValue("origin", { value: "agent" }, after), "An agent");
});

test("the runs of scripts add up the same in the question of the page, its series and its lists", async () => {
  const api = createFixtureApi({ sessionCount: 300 });
  const request = { period: "all", frequency: "week" as const, comparison: "none" as const };
  const scripts = await api.scripts({ ...request, limit: 100 });
  const runs = await api.series(request, "script-runs", null);
  const kinds = await api.series(request, "script-runs", "script-kind");
  const outcomes = await Promise.all(["completed", "failed", "cancelled", "interrupted"].map(outcome => api.series(request, `script-runs-${outcome}`, null)));
  const total = (result: SeriesResult) => result.series.reduce((sum, line) => sum + line.total, 0);
  assert.ok(scripts.totals.runs > 0);
  assert.equal(total(runs), scripts.totals.runs);
  assert.equal(total(kinds), scripts.totals.runs, "library, inline and unknown runs are every run");
  assert.deepEqual(new Set(kinds.series.map(line => line.key)), new Set(["library", "inline", "unknown"]));
  assert.equal(outcomes.reduce((sum, result) => sum + total(result), 0), scripts.totals.completed + scripts.totals.failed + scripts.totals.cancelled + scripts.totals.interrupted);
  assert.equal(scripts.scripts.reduce((sum, row) => sum + row.runs, 0), scripts.totals.runs);
  assert.equal(scripts.scripts.reduce((sum, row) => sum + row.spark.reduce((a, b) => a + b, 0), 0), scripts.totals.runs);
  assert.ok(scripts.recent.length > 0 && scripts.recent.length <= 20);
  assert.ok(scripts.adoption.every(row => row.turnsWithScript <= row.turns));
  // A step of a library script is named after its script; the code sent to exec has none.
  const steps = await api.details(request, "script-step-failed");
  assert.ok(steps.rows.length > 0 && steps.rows.every(row => /^[a-z][a-z-]*\/[a-z]+$/.test(row.name)));
  // The calls scripts made of a tool are a part of its calls.
  const tools = await api.tools({ ...request, limit: 50 });
  assert.ok(tools.rows.some(row => row.scriptCalls > 0) && tools.rows.every(row => row.scriptCalls <= row.calls));
  // A filter of the origin keeps the runs of the turns it started.
  const yours = await api.scripts({ ...request, filter: { origin: "you" } });
  assert.ok(yours.totals.runs < scripts.totals.runs && yours.query.ignoredFilters.length === 0);
});

test("every tool of the fixture has a share of the calls: no cell and no row of the tools reads NaN", async () => {
  const numbers = (row: object) => Object.values(row).filter(value => typeof value === "number");
  const data = generateFixtureData({ today: "2026-10-09", sessionCount: 300 });
  for (const cell of data.cells) for (const tool of cell.tools) assert.ok(numbers(tool).every(Number.isFinite), `${tool.tool} in ${cell.session}`);
  assert.deepEqual(new Set(data.cells.flatMap(cell => cell.tools.map(tool => tool.tool))), new Set(fixtureTools.map(tool => tool.tool)), "every tool is called");
  const tools = await createFixtureApi({ sessionCount: 300 }).tools({ period: "all", frequency: "week", comparison: "none", limit: 50 });
  assert.ok(tools.rows.length > 0);
  for (const row of tools.rows) assert.ok(numbers(row).every(Number.isFinite), row.tool);
});

test("the names of the scripts, of their kinds, of their outcomes and of who started them read in every language", () => {
  for (const locale of locales) {
    const t = (key: Parameters<typeof translate>[1], parameters?: Readonly<Record<string, string | number>>) => translate(locale, key, parameters);
    assert.notEqual(scriptLabel(t, "(inline)"), "(inline)");
    assert.notEqual(scriptLabel(t, "(unknown)"), "(unknown)");
    assert.equal(scriptLabel(t, "review-pr"), "review-pr", "a library script keeps its name");
    for (const kind of ["library", "inline", "unknown"]) assert.notEqual(scriptKindLabel(t, kind), kind);
    assert.equal(scriptStatusLabel(t, "cancelled"), t("Stopped"));
    assert.equal(scriptOriginLabel(t, "resume"), t("A resume"));
    assert.equal(scriptOriginLabel(t, "you"), senderLabel(t, "you"));
    assert.equal(creatorLabel(t, "script"), t("A script"));
    assert.equal(filterValueLabel(t, "toolKind", "script"), t("Scripts"));
  }
});

test("a tool the plugin has under two keys is one row, one box and one cell: its numbers are added up and its keys are kept", () => {
  const row = (tool: string, kind: string, calls: number, more: Partial<Parameters<typeof mergeToolRows>[0][number]> = {}) => ({ kind, tool, calls, failures: 1, failureRate: 1 / calls, timeMs: calls * 10, p50Ms: 100, p90Ms: 400, maxMs: 900, bytesIn: 10, bytesOut: 20, spark: [calls, 0], scriptCalls: 3, ...more });
  const merged = mergeToolRows([row("ToolCall:mcp__github__issue_read", "mcp", 30, { p50Ms: 100, maxMs: 500 }), row("ToolCall:read_file", "files", 50), row("McpToolCall:mcp__github__issue_read", "mcp", 10, { p50Ms: 500, maxMs: 900, spark: [4, 6] }),
    row("ToolCall:alta", "alta", 5), row("Skill:alta", "skill", 2), row("ToolCall:mcp__jira__issue_read", "mcp", 1, { p50Ms: undefined })]);
  assert.deepEqual(merged.map(item => [item.name, item.server, item.kind, item.calls]), [["issue_read", "github", "mcp", 40], ["read_file", null, "files", 50], ["alta", null, "alta", 5], ["alta", null, "skill", 2], ["issue_read", "jira", "mcp", 1]],
    "the same name under another server or another kind is another tool");
  const issue = merged[0];
  assert.deepEqual(issue.keys, ["ToolCall:mcp__github__issue_read", "McpToolCall:mcp__github__issue_read"]);
  assert.equal(issue.tool, "ToolCall:mcp__github__issue_read", "the key with the most calls names the row");
  assert.deepEqual([issue.failures, issue.failureRate, issue.timeMs, issue.maxMs, issue.bytesIn, issue.bytesOut, issue.scriptCalls], [2, 2 / 40, 400, 900, 20, 40, 6]);
  assert.deepEqual(issue.spark, [34, 6]);
  assert.equal(issue.p50Ms, (100 * 30 + 500 * 10) / 40, "a median does not add up: the medians weighted by their calls");
  assert.equal(merged[4].p50Ms, undefined);
  assert.deepEqual(merged[1].keys, ["ToolCall:read_file"]);

  const ranked = (key: string, detail: string, value: number) => ({ key, label: key, detail, value, share: value / 100, tokens: 0, timeMs: value, calls: value, requests: 0, spark: [value] });
  const top = mergeRankedTools([ranked("shell", "shell", 50), ranked("McpToolCall:mcp__github__issue_read", "mcp", 20), ranked("ToolCall:mcp__github__issue_read", "mcp", 35), ranked("ToolCall:grep", "search", 40)]);
  assert.deepEqual(top.map(item => [item.key, item.value, item.calls, item.spark[0]]), [["ToolCall:mcp__github__issue_read", 55, 55, 55], ["shell", 50, 50, 50], ["ToolCall:grep", 40, 40, 40]]);

  // The durations of the keys of one tool are one distribution: the plugin cuts every distribution at the same edges.
  const steps = mergeSteps([[{ lower: 1, upper: 2, count: 3 }, { lower: 4, upper: 8, count: 1 }], [{ lower: 2, upper: 4, count: 5 }, { lower: 4, upper: 8, count: 2 }], []]);
  assert.deepEqual(steps, [{ lower: 1, upper: 2, count: 3 }, { lower: 2, upper: 4, count: 5 }, { lower: 4, upper: 8, count: 3 }]);
  assert.equal(stepsCount(steps), 11);
});

test("an axis of time steps by a round time and starts at 0", () => {
  const minute = 60_000, hour = 60 * minute;
  assert.deepEqual(timeAxis(69.4 * hour), { interval: 12 * hour, max: 72 * hour });
  assert.deepEqual(timeAxis(5.2 * hour), { interval: hour, max: 6 * hour });
  assert.deepEqual(timeAxis(50 * minute), { interval: 10 * minute, max: 50 * minute });
  assert.deepEqual(timeAxis(7 * minute), { interval: 2 * minute, max: 8 * minute });
  assert.deepEqual(timeAxis(40_000), { interval: 10_000, max: 40_000 });
  assert.deepEqual(timeAxis(900), { interval: 200, max: 1000 });
  assert.deepEqual(timeAxis(20 * 24 * hour), { interval: 5 * 24 * hour, max: 20 * 24 * hour });
  assert.deepEqual(timeAxis(700 * 24 * hour), { interval: 200 * 24 * hour, max: 800 * 24 * hour });
  for (const top of [1, 999, 61_000, 3.3 * hour, 26 * hour, 3_000 * hour]) {
    const axis = timeAxis(top);
    assert.ok(axis.max >= top && axis.max / axis.interval <= 6 && Number.isInteger(axis.max / axis.interval), `${top}: ${JSON.stringify(axis)}`);
  }
  assert.ok(timeAxis(0).max > 0 && timeAxis(Number.NaN).max > 0);
  assert.deepEqual([0, 500, 30_000, 15 * minute, 90 * minute, 12 * hour, 72 * hour, 1_200 * hour].map(value => fmt.axis("ms", value)), ["0", "500 ms", "30 s", "15 min", "1 h 30", "12 h", "72 h", "1,200 h"]);
  assert.equal(fmt.axis("ms", 90_000), "1 min 30 s");

  // A time chart: the marks of its axis are the round ones, up to the highest bar, and up to the compared period when that is higher.
  const marks = (result: SeriesResult) => {
    const axis = (timeSeriesOption({ result, kind: "bar", fmt, color: () => "#000", previousName: "Previous", otherName: "Other", muted: "#888" }).option as any).yAxis;
    return Array.from({ length: Math.round(axis.max / axis.interval) + 1 }, (_, index) => axis.axisLabel.formatter(axis.min + index * axis.interval));
  };
  const time = series([[13 * hour, 40 * hour, 9 * hour], [0, 29.4 * hour, 2 * hour]]);
  assert.deepEqual(marks({ ...time, unit: "ms" }), ["0", "12 h", "24 h", "36 h", "48 h", "60 h", "72 h"]);
  const compared = { ...time, unit: "ms", series: [{ ...time.series[0], values: [hour, 2 * hour, hour], previous: [hour, 9.5 * hour, hour], total: 4 * hour }] };
  assert.deepEqual(marks(compared), ["0", "2 h", "4 h", "6 h", "8 h", "10 h"]);
  const counts = (timeSeriesOption({ result: series([[1, 2, 3]]), kind: "bar", fmt, color: () => "#000", previousName: "Previous", otherName: "Other", muted: "#888" }).option as any).yAxis;
  assert.equal(counts.interval, undefined, "only an axis of time is given its step");
});

test("a model two providers have is told apart by its provider, where a row would otherwise read like another", async () => {
  const name = providerNamer([{ key: "codex", name: "Codex" }, { key: "copilot", name: "GitHub Copilot" }]);
  const rows = [{ provider: "codex", model: "gpt-5.6-sol" }, { provider: "copilot", model: "gpt-5.6-sol" }, { provider: "codex", model: "gpt-6-astra" }, { provider: "kimi", model: "k3" }];
  assert.deepEqual([...modelNames(rows, name)], [["codex/gpt-5.6-sol", "gpt-5.6-sol (Codex)"], ["copilot/gpt-5.6-sol", "gpt-5.6-sol (GitHub Copilot)"], ["codex/gpt-6-astra", "gpt-6-astra"], ["kimi/k3", "k3"]]);
  assert.equal(new Set(modelNames(rows, name).values()).size, rows.length, "no two rows read the same");
  // Only the rows that are drawn count: a model whose other provider is not among them keeps its name alone.
  assert.deepEqual([...modelNames(rows.slice(0, 1), name).values()], ["gpt-5.6-sol"]);
  // A name with its provider has the room it needs beside its bar, within a bound.
  const width = (names: readonly string[]) => (partsOption({ items: names.map(item => ({ name: item, parts: [1] })), partNames: ["Tokens"], fmt, colors: ["#000"], unit: "tokens" }).option as any).yAxis.axisLabel.width as number;
  assert.equal(width(["k3", "gpt-6-sol"]), 130);
  assert.ok(width(["claude-opus-5-5 (Claude Code)", "k3"]) >= 29 * 7, "the longest name is not cut");
  assert.equal(width(["a model with a name that is much longer than any provider would give it"]), 210);
  // The filter names a model whatever its provider: it is offered once, with the providers that have it.
  const models = { rows: rows.map(row => ({ ...row })), efforts: [] } as never;
  const choices = filterChoices("model", { models, projects: null, spaces: [], word: (_key: string, value: string) => value, provider: name });
  assert.deepEqual(choices, [{ value: "gpt-5.6-sol", label: "gpt-5.6-sol", detail: "Codex, GitHub Copilot" }, { value: "gpt-6-astra", label: "gpt-6-astra", detail: "Codex" }, { value: "k3", label: "k3", detail: "kimi" }]);
});

test("who sent a prompt has a name, the senders the plugin folds together too", () => {
  const t = (key: string) => translate("en", key as never);
  assert.deepEqual(["you", "agent", "automation", "reminder", "other"].map(sender => senderLabel(t, sender)), ["You", "An agent", "An automation", "A reminder", "Other"]);
});

test("the provenance of a prompt the host sent has the name the timeline gives it, an unknown one its words", () => {
  const t = (key: string) => translate("en", key as never);
  assert.deepEqual(["background-job", "agent-session", "reminder", "user-review", "user-answer", "automation", "model-fallback", "code-review"].map(id => provenanceLabel(t, id)),
    ["Background job", "Agent message", "Reminder", "User review", "User answer", "Automation", "Model fallback", "Code review"]);
  const fr = (key: string) => translate("fr", key as never);
  assert.equal(provenanceLabel(fr, "reminder"), "Rappel");
  assert.equal(provenanceLabel(fr, "code-review"), "Code review", "an identifier this version does not know is not translated");
});

test("a skill source reads as its name, the skill of an MCP server as MCP and its server", () => {
  const t = (key: string, parameters?: Readonly<Record<string, string | number>>) => translate("en", key as never, parameters as never);
  assert.deepEqual(["project", "user", "builtin", "plugin", "claude-code", "mcp:acme", "mcp:my-server.v2", undefined, "other"].map(source => skillSourceLabel(t, source)),
    ["Project", "Yours", "CodeAlta", "Plugin", "Claude Code", "MCP · acme", "MCP · my-server.v2", "Unknown source", "Unknown source"]);
});

test("an average of no request is a hole in its line, not a point at zero", () => {
  const line = (key: string, values: number[]) => ({ key, label: key, values, total: values.reduce((sum, value) => sum + value, 0) });
  const base = { query: { period: "7d", from: "2026-10-03", to: "2026-10-09", frequency: "day" as const, timeZone: "UTC", coverage: { complete: true, historyState: "done" }, ignoredFilters: [], notes: [] },
    buckets: [0, 1, 2].map(index => ({ index, start: `2026-10-0${index + 3}T00:00`, label: `10-0${index + 3}` })) };
  const fill: SeriesResult = { ...base, metric: "context-fill", unit: "ratio", group: "model", series: [line("opus", [0.4, 0, 0.6]), line("sol", [0, 0.2, 0])] };
  const samples: SeriesResult = { ...base, metric: "context-samples", unit: "count", group: "model", series: [line("opus", [3, 0, 5])] };
  const masked = maskSeries(fill, samples);
  assert.equal(masked.series[0].values[0], 0.4);
  assert.ok(Number.isNaN(masked.series[0].values[1]), "no request that day: no average");
  assert.equal(masked.series[0].values[2], 0.6);
  assert.deepEqual([...masked.series[1].values], [0, 0.2, 0], "a line the samples do not have is left as it is");
  assert.equal(masked.unit, "ratio");
  assert.equal(masked.series[0].total, fill.series[0].total, "the average of the period is the plugin's");
  const drawn = timeSeriesOption({ result: masked, kind: "line", fmt, color: () => "#111", previousName: "p", otherName: "o", muted: "#888" });
  assert.equal((drawn.option.series as { data: (number | null)[] }[])[0].data[1], null);
});

test("the sessions at once, the fill of the context and the depth of the sub-agents are answered as the plugin answers them", async () => {
  const api = createFixtureApi({ sessionCount: 300 });
  const atOnce = await api.series({ period: "30d", frequency: "day" }, "sessions-at-once", null);
  assert.equal(atOnce.unit, "count");
  assert.equal(atOnce.series.length, 1);
  assert.ok(atOnce.series[0].total >= 2, "sessions of the fixture do run in the same hour");
  assert.equal(atOnce.series[0].total, Math.max(...atOnce.series[0].values), "the total of the line is the most of the period, not a sum");
  const fill = await api.series({ period: "30d", frequency: "day", limit: 6 }, "context-fill", "model");
  const samples = await api.series({ period: "30d", frequency: "day", limit: 6 }, "context-samples", "model");
  assert.equal(fill.unit, "ratio");
  assert.ok(fill.series.length >= 2);
  for (const line of fill.series) {
    assert.ok(line.total > 0 && line.total < 1, `${line.key}: an average fill is a share of the window`);
    assert.ok(samples.series.some(other => other.key === line.key), `${line.key} has its samples`);
    assert.ok(line.values.every(value => value >= 0 && value <= 1));
  }
  const depth = await api.details({ period: "all" }, "sub-agent-depth");
  assert.equal(depth.list, "sub-agent-depth");
  assert.deepEqual(depth.rows.map(row => Number(row.name)), [...depth.rows.map(row => Number(row.name))].sort((a, b) => a - b), "the rows are in the order of the depth");
  assert.equal(depth.rows[0].name, "1");
  assert.equal(depth.rows.reduce((sum, row) => sum + row.count, 0), depth.total);
  const t = (key: string, values?: Record<string, string | number>) => key.replace("{count}", String(values?.count ?? ""));
  assert.equal(depthLabel(t as never, 1), "Sub-agents of your sessions");
  assert.equal(depthLabel(t as never, 2), "Sub-agents of sub-agents");
  assert.equal(depthLabel(t as never, 4), "4 levels down");
  assert.equal(depthLabel(t as never, 1, true), "At least 1 level down");
  assert.equal(depthLabel(t as never, 2, true), "At least 2 levels down");
  assert.equal(depthLabel(t as never, 4, true), "At least 4 levels down");
});

test("every sentence of the canvas is translated in all the languages, with the same placeholders", async () => {
  const { statisticsMessages } = await import("./messages");
  const placeholders = (text: string) => [...text.matchAll(/\{(\w+)\}/g)].map(match => match[1]).sort().join(",");
  for (const [key, row] of Object.entries(statisticsMessages)) {
    assert.equal(row.length, 5, key);
    for (const text of row) {
      assert.ok(text.trim().length > 0, key);
      assert.equal(placeholders(text), placeholders(key), `${key}: ${text}`);
    }
    assert.ok(key in messages, `${key} is in the dictionary`);
  }
  assert.equal(translate("fr", "Statistics of your sessions"), "Statistiques de vos sessions");
  assert.equal(translate("fr", "Generation performance"), "Performances de génération");
  assert.equal(translate("ja", "Mean TTFT"), "平均初回トークン時間");
  assert.equal(translate("zh-CN", "≈{count} tok/s", { count: 40 }), "≈40 词元/秒");
  assert.equal(translate("ja", "Reading the history"), "履歴を読み込み中");
  assert.equal(translate("de", "{count} sub-agents", { count: 3 }), "3 Unteragenten");
  for (const locale of locales) assert.ok(translate(locale, "Overview").length > 0);
});
