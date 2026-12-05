using System.Text;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Tests;

[TestClass]
public sealed class AgentSessionJournalFileTests
{
    [TestMethod]
    public async Task WithPathLockAsync_SamePathWaitsForCurrentOwner()
    {
        using var temp = TestTempDirectory.Create();
        var journalFile = new AgentSessionJournalFile();
        var path = Path.Combine(temp.Path, "session.jsonl");
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var firstTask = journalFile.WithPathLockAsync(
            path,
            async () =>
            {
                firstEntered.SetResult();
                await releaseFirst.Task.ConfigureAwait(false);
            },
            CancellationToken.None);

        await firstEntered.Task.WithinAsync(TestTime.Seconds(1)).ConfigureAwait(false);

        var secondTask = journalFile.WithPathLockAsync(
            path,
            () =>
            {
                secondEntered.SetResult();
                return Task.CompletedTask;
            },
            CancellationToken.None);

        await Task.Delay(100).ConfigureAwait(false);
        Assert.IsFalse(secondEntered.Task.IsCompleted);

        releaseFirst.SetResult();
        await Task.WhenAll(firstTask, secondTask).WithinAsync(TestTime.Seconds(1)).ConfigureAwait(false);
        Assert.IsTrue(secondEntered.Task.IsCompleted);
    }

    [TestMethod]
    public async Task WithPathLockAsync_DifferentPathsRunConcurrently()
    {
        using var temp = TestTempDirectory.Create();
        var journalFile = new AgentSessionJournalFile();
        var firstPath = Path.Combine(temp.Path, "session-1.jsonl");
        var secondPath = Path.Combine(temp.Path, "session-2.jsonl");
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var firstTask = journalFile.WithPathLockAsync(
            firstPath,
            async () =>
            {
                firstEntered.SetResult();
                await releaseFirst.Task.ConfigureAwait(false);
            },
            CancellationToken.None);

        await firstEntered.Task.WithinAsync(TestTime.Seconds(1)).ConfigureAwait(false);

        var secondTask = journalFile.WithPathLockAsync(
            secondPath,
            () => Task.CompletedTask,
            CancellationToken.None);

        await secondTask.WithinAsync(TestTime.Seconds(1)).ConfigureAwait(false);
        Assert.IsFalse(firstTask.IsCompleted);

        releaseFirst.SetResult();
        await firstTask.WithinAsync(TestTime.Seconds(1)).ConfigureAwait(false);
    }

    // What a power loss leaves at the end of a journal: zeros in place of the last bytes, after a whole record or in
    // one, a record cut inside a character, and a record cut in its JSON.
    private static IEnumerable<object[]> CutRecords =>
    [
        [new byte[700]],
        [(byte[])[.. "{\"$type\":\"contentCompleted\",\"content\":\"caf"u8, .. new byte[300]]],
        [(byte[])[.. "{\"$type\":\"contentCompleted\",\"content\":\"caf"u8, 0xc3]],
        ["{\"$type\":\"contentCompleted\",\"content\":\"caf\\"u8.ToArray()],
        // Longer than the block the end of the journal is searched with.
        [new byte[200 * 1024]],
    ];

    [TestMethod]
    [DynamicData(nameof(CutRecords))]
    public async Task Append_AfterALastRecordThatWasCut_RemovesItAndLeavesWholeRecords(byte[] cut)
    {
        using var temp = TestTempDirectory.Create();
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var kept = encoding.GetBytes("{\"a\":\"é\"}" + Environment.NewLine);
        var added = encoding.GetBytes("{\"b\":2}" + Environment.NewLine);
        var appends = new Func<AgentSessionJournalFile, string, Task<JournalAppend?>>[]
        {
            async (file, path) =>
            {
                JournalAppend? tracked = null;
                await file.AppendLinesTrackedAsync(path, ["{\"b\":2}"], encoding, append => tracked = append, CancellationToken.None).ConfigureAwait(false);
                return tracked;
            },
            async (file, path) =>
            {
                await file.AppendLinesAsync(path, ["{\"b\":2}"], encoding, CancellationToken.None).ConfigureAwait(false);
                return null;
            },
            async (file, path) => (await file.AppendLinesWithRequiredFirstLineTrackedAsync(path, "{\"a\":\"é\"}", ["{\"b\":2}"], encoding,
                static line => line == "{\"a\":\"é\"}", static _ => false, CancellationToken.None).ConfigureAwait(false)).ToAppend(),
        };
        for (var index = 0; index < appends.Length; index++)
        {
            var path = Path.Combine(temp.Path, $"journal-{index}.jsonl");
            await File.WriteAllBytesAsync(path, [.. kept, .. cut]).ConfigureAwait(false);

            var append = await appends[index](new AgentSessionJournalFile(), path).ConfigureAwait(false);

            CollectionAssert.AreEqual((byte[])[.. kept, .. added], await File.ReadAllBytesAsync(path).ConfigureAwait(false));
            if (append is { } tracked)
            {
                Assert.AreEqual(kept.Length, tracked.Before!.Value.Length, "The append starts where the whole records end.");
                Assert.IsTrue(tracked.IsContinuous);
            }
        }

        // A journal that only holds a cut record is one without a record.
        var alone = Path.Combine(temp.Path, "alone.jsonl");
        await File.WriteAllBytesAsync(alone, cut).ConfigureAwait(false);
        await new AgentSessionJournalFile().AppendLinesAsync(alone, ["{\"b\":2}"], encoding, CancellationToken.None).ConfigureAwait(false);
        CollectionAssert.AreEqual(added, await File.ReadAllBytesAsync(alone).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task Append_AfterAWholeLastRecordWithoutItsLineEnd_KeepsIt()
    {
        using var temp = TestTempDirectory.Create();
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var path = Path.Combine(temp.Path, "journal.jsonl");
        var file = new AgentSessionJournalFile();

        await File.WriteAllTextAsync(path, "{\"a\":1}\n{\"b\":\"é\"}", encoding).ConfigureAwait(false);
        await file.AppendLinesAsync(path, ["{\"c\":3}"], encoding, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual("{\"a\":1}\n{\"b\":\"é\"}" + Environment.NewLine + "{\"c\":3}" + Environment.NewLine, await File.ReadAllTextAsync(path, encoding).ConfigureAwait(false));

        // The cut fell between the carriage return and the line feed, here in a journal another instance wrote.
        await File.WriteAllTextAsync(path, "{\"a\":1}\r\n{\"b\":2}\r", encoding).ConfigureAwait(false);
        await new AgentSessionJournalFile().AppendLinesAsync(path, ["{\"c\":3}"], encoding, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual("{\"a\":1}\r\n{\"b\":2}\r\n{\"c\":3}" + Environment.NewLine, await File.ReadAllTextAsync(path, encoding).ConfigureAwait(false));

        // Zeros stand for the line end that was never written, after the carriage return or in place of both: only they go.
        await File.WriteAllTextAsync(path, "{\"a\":1}\n{\"b\":2}\0\0\0", encoding).ConfigureAwait(false);
        await new AgentSessionJournalFile().AppendLinesAsync(path, ["{\"c\":3}"], encoding, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual("{\"a\":1}\n{\"b\":2}" + Environment.NewLine + "{\"c\":3}" + Environment.NewLine, await File.ReadAllTextAsync(path, encoding).ConfigureAwait(false));
        await File.WriteAllTextAsync(path, "{\"a\":1}\r\n{\"b\":2}\r\0\0", encoding).ConfigureAwait(false);
        await new AgentSessionJournalFile().AppendLinesAsync(path, ["{\"c\":3}"], encoding, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual("{\"a\":1}\r\n{\"b\":2}\r\n{\"c\":3}" + Environment.NewLine, await File.ReadAllTextAsync(path, encoding).ConfigureAwait(false));

        // A second write was cut after such zeros, or after such a carriage return: the whole record before them stays.
        await File.WriteAllTextAsync(path, "{\"a\":1}\n{\"b\":2}\0\0\0{\"cut\":", encoding).ConfigureAwait(false);
        await new AgentSessionJournalFile().AppendLinesAsync(path, ["{\"c\":3}"], encoding, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual("{\"a\":1}\n{\"b\":2}" + Environment.NewLine + "{\"c\":3}" + Environment.NewLine, await File.ReadAllTextAsync(path, encoding).ConfigureAwait(false));
        await File.WriteAllTextAsync(path, "{\"a\":1}\r\n{\"b\":2}\r{\"cut\":", encoding).ConfigureAwait(false);
        await new AgentSessionJournalFile().AppendLinesAsync(path, ["{\"c\":3}"], encoding, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual("{\"a\":1}\r\n{\"b\":2}\r\n{\"c\":3}" + Environment.NewLine, await File.ReadAllTextAsync(path, encoding).ConfigureAwait(false));
        // Zeros that follow no whole record are of the cut record, and go with it.
        await File.WriteAllTextAsync(path, "{\"a\":1}\n{\"b\":\0\0\0{\"cut\":", encoding).ConfigureAwait(false);
        await new AgentSessionJournalFile().AppendLinesAsync(path, ["{\"c\":3}"], encoding, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual("{\"a\":1}\n{\"c\":3}" + Environment.NewLine, await File.ReadAllTextAsync(path, encoding).ConfigureAwait(false));
    }

    // A write followed the zeros that stand for the line end of a whole record, and lost only its own line end: both
    // records are whole. They stay, on one line that gets its line end, and the read that meets the line separates them.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Append_AfterTwoWholeRecordsWithZerosBetweenThem_KeepsBoth(bool afterAWholeRecord)
    {
        using var temp = TestTempDirectory.Create();
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var path = Path.Combine(temp.Path, "journal.jsonl");
        var first = afterAWholeRecord
            ? new AgentContentCompletedEvent(new("p"), "s", DateTimeOffset.UnixEpoch, null, AgentContentKind.User, "c", null, "prompt").ToJson()
            : string.Empty;
        var second = new AgentContentCompletedEvent(new("p"), "s", DateTimeOffset.UnixEpoch, null, AgentContentKind.Assistant, "d", null, "answer").ToJson();
        await File.WriteAllTextAsync(path, "{\"a\":1}\n" + first + "\0\0\0" + second + "\0\0", encoding).ConfigureAwait(false);
        var file = new AgentSessionJournalFile();

        await file.AppendLinesAsync(path, ["{\"c\":3}"], encoding, CancellationToken.None).ConfigureAwait(false);

        var added = Environment.NewLine + "{\"c\":3}" + Environment.NewLine;
        Assert.AreEqual("{\"a\":1}\n" + first + "\0\0\0" + second + added, await File.ReadAllTextAsync(path, encoding).ConfigureAwait(false));
        Assert.IsTrue(await file.SeparateJoinedRecordsAsync(path, null, CancellationToken.None).ConfigureAwait(false));
        var lines = (await File.ReadAllTextAsync(path, encoding).ConfigureAwait(false)).Split('\n').Select(static line => line.Trim()).Where(static line => line.Length > 0).ToArray();
        string[] expected = afterAWholeRecord ? ["{\"a\":1}", first, second, "{\"c\":3}"] : ["{\"a\":1}", second, "{\"c\":3}"];
        CollectionAssert.AreEqual(expected, lines);
    }

    // The end that is remembered as whole is the one that was looked at: a journal of another encoding, which is left
    // as it is, is appended to again and again without an error.
    [TestMethod]
    public async Task Append_ToAJournalOfAnotherEncoding_LeavesWhatItHolds()
    {
        using var temp = TestTempDirectory.Create();
        var path = Path.Combine(temp.Path, "journal.jsonl");
        var unicode = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
        await File.WriteAllTextAsync(path, "{\"a\":1}\n", unicode).ConfigureAwait(false);
        var before = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
        var file = new AgentSessionJournalFile();

        await file.AppendLinesAsync(path, ["{\"b\":2}"], new UnicodeEncoding(false, false), CancellationToken.None).ConfigureAwait(false);
        await file.AppendLinesAsync(path, ["{\"c\":3}"], new UnicodeEncoding(false, false), CancellationToken.None).ConfigureAwait(false);

        var after = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
        CollectionAssert.AreEqual(before, after[..before.Length]);
        Assert.AreEqual("{\"a\":1}\n{\"b\":2}" + Environment.NewLine + "{\"c\":3}" + Environment.NewLine, unicode.GetString(after[2..]));
    }

    // A write of normal operation reads no journal: one whose end a store vouches for, or that this instance wrote last,
    // is appended to while nothing can open it for reading.
    [TestMethod]
    public async Task Append_ToAJournalWhoseEndIsKnown_OpensNoJournalForReading()
    {
        using var temp = TestTempDirectory.Create();
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var path = Path.Combine(temp.Path, "journal.jsonl");
        await File.WriteAllTextAsync(path, "{\"a\":1}" + Environment.NewLine, encoding).ConfigureAwait(false);
        var file = new AgentSessionJournalFile();
        Assert.IsFalse(file.IsEndKnown(path));
        file.TrustEnd(path, JournalStamp.Read(path)!.Value);
        Assert.IsTrue(file.IsEndKnown(path));

        await using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Write))
        {
            await file.AppendLinesAsync(path, ["{\"b\":2}"], encoding, CancellationToken.None).WithinAsync(TestTime.Seconds(30)).ConfigureAwait(false);
            await file.AppendLinesAsync(path, ["{\"c\":3}"], encoding, CancellationToken.None).WithinAsync(TestTime.Seconds(30)).ConfigureAwait(false);
        }

        Assert.AreEqual(string.Concat(new[] { "{\"a\":1}", "{\"b\":2}", "{\"c\":3}" }.Select(static line => line + Environment.NewLine)), await File.ReadAllTextAsync(path, encoding).ConfigureAwait(false));
    }

    // A record larger than a page of the history is not taken for a cut one because of its size: a reader of the whole
    // history reads it.
    [TestMethod]
    public async Task Append_AfterALastRecordLargerThanAPage_RemovesItOnlyWhenItIsCut()
    {
        using var temp = TestTempDirectory.Create();
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var path = Path.Combine(temp.Path, "journal.jsonl");
        var kept = "{\"a\":1}" + Environment.NewLine;
        var added = "{\"c\":3}" + Environment.NewLine;
        var text = new string('x', AgentJournalHistoryReader.TimelineRecordBytes + 1024);
        var large = "{\"b\":[\"" + text + "\",{}]}";

        await File.WriteAllTextAsync(path, kept + large, encoding).ConfigureAwait(false);
        await new AgentSessionJournalFile().AppendLinesAsync(path, ["{\"c\":3}"], encoding, CancellationToken.None).ConfigureAwait(false);
        Assert.AreEqual(kept + large + Environment.NewLine + added, await File.ReadAllTextAsync(path, encoding).ConfigureAwait(false), "Whole but for its line end: kept.");

        // Cut in its text, then after the brace of an object it holds.
        foreach (var cut in new[] { large[..^12], large[..^2] })
        {
            await File.WriteAllTextAsync(path, kept + cut, encoding).ConfigureAwait(false);
            await new AgentSessionJournalFile().AppendLinesAsync(path, ["{\"c\":3}"], encoding, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(kept + added, await File.ReadAllTextAsync(path, encoding).ConfigureAwait(false));
        }
    }

    [TestMethod]
    public async Task Append_LooksAtTheEndOfAJournalAgain_AfterAnotherWriterLeftACutRecord()
    {
        using var temp = TestTempDirectory.Create();
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var path = Path.Combine(temp.Path, "journal.jsonl");
        var file = new AgentSessionJournalFile();
        await file.AppendLinesAsync(path, ["{\"a\":1}"], encoding, CancellationToken.None).ConfigureAwait(false);
        await File.AppendAllTextAsync(path, "{\"b\":", encoding).ConfigureAwait(false);

        await file.AppendLinesAsync(path, ["{\"c\":3}"], encoding, CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual("{\"a\":1}" + Environment.NewLine + "{\"c\":3}" + Environment.NewLine, await File.ReadAllTextAsync(path, encoding).ConfigureAwait(false));
    }

    // Another writer leaves a cut record just after the end of the journal was looked at and found whole: that look is
    // not trusted for the journal as it is now, the end is looked at again, and the cut record is removed.
    [TestMethod]
    public async Task Append_DoesNotTrustALookAtAnEnd_ThatAnotherWriterChangedSince()
    {
        using var temp = TestTempDirectory.Create();
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var path = Path.Combine(temp.Path, "journal.jsonl");
        await File.WriteAllTextAsync(path, "{\"a\":1}\n", encoding).ConfigureAwait(false);
        var looks = 0;
        var file = new AgentSessionJournalFile();
        file.EndLooked = looked =>
        {
            if (looks++ == 0)
            {
                File.AppendAllText(looked, "{\"b\":", encoding);
            }
        };

        await file.AppendLinesAsync(path, ["{\"c\":3}"], encoding, CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual("{\"a\":1}\n{\"c\":3}" + Environment.NewLine, await File.ReadAllTextAsync(path, encoding).ConfigureAwait(false));
        Assert.AreEqual(2, looks, "the end is looked at again once it is whole");
    }

    [TestMethod]
    public async Task SeparateJoinedRecords_GivesTheWholeRecordALineOfItsOwn_AndLeavesEveryOtherLine()
    {
        using var temp = TestTempDirectory.Create();
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        // An event that holds objects with a type of their own, and text that looks like the start of a record.
        var whole = new AgentRawEvent(new("p"), "s", DateTimeOffset.UnixEpoch, "local.fixture",
            System.Text.Json.JsonDocument.Parse("{\"parts\":[{\"$type\":\"text\",\"value\":\"é {\\\"$type\\\":\\\"x\\\"}\"}]}").RootElement.Clone(), null).ToJson();
        var other = new AgentContentCompletedEvent(new("p"), "s", DateTimeOffset.UnixEpoch, null, AgentContentKind.User, "c", null, "prompt").ToJson();
        var cut = whole[..(whole.IndexOf("\"value\"", StringComparison.Ordinal) + 4)];
        var zeros = new string('\0', 300);
        // Longer than a blank line may be for the readers that tell one by its end.
        var longCut = new string('\0', 1200);
        string[] lines =
        [
            whole + "\n",
            cut + whole + "\r\n",
            "{broken\n",
            zeros + whole + "\n",
            "no event {\"$type\":\"x\"} ends this line\n",
            // The cut fell between the carriage return and the line feed of a whole record: both records are kept.
            other + "\r" + whole + "\r\n",
            // A whole record and the next one with nothing between them: no byte can be given to a line end.
            other + whole + "\n",
            longCut + other + "\n",
            // Zeros stand for the line end of a whole record, after its carriage return or in place of both: it is kept.
            other + "\0\0\0" + whole + "\n",
            other + "\r\0\0" + whole + "\n",
            cut,
        ];
        string[] separated =
        [
            lines[0],
            "\n" + new string(' ', cut.Length - 2) + "\n" + whole + "\r\n",
            lines[2],
            "\n" + new string(' ', zeros.Length - 2) + "\n" + whole + "\n",
            lines[4],
            other + "\n" + whole + "\r\n",
            lines[6],
            "\n" + new string(' ', 174) + "\n" + new string(' ', 511) + "\n" + new string(' ', 511) + "\n" + other + "\n",
            other + "\n \n" + whole + "\n",
            other + "\r\n\n" + whole + "\n",
            lines[10],
        ];
        var path = Path.Combine(temp.Path, "journal.jsonl");
        await File.WriteAllTextAsync(path, string.Concat(lines), encoding).ConfigureAwait(false);
        var file = new AgentSessionJournalFile();

        // One line, by its start: a read of a page met it there.
        var ofZeros = encoding.GetByteCount(string.Concat(lines.Take(3)));
        Assert.IsFalse(await file.SeparateJoinedRecordsAsync(path, ofZeros + 1, CancellationToken.None).ConfigureAwait(false), "Not the start of a line.");
        Assert.IsFalse(await file.SeparateJoinedRecordsAsync(path, 0, CancellationToken.None).ConfigureAwait(false), "A whole record.");
        Assert.IsTrue(await file.SeparateJoinedRecordsAsync(path, ofZeros, CancellationToken.None).ConfigureAwait(false));
        Assert.AreEqual(string.Concat([.. lines.Take(3), separated[3], .. lines.Skip(4)]), await File.ReadAllTextAsync(path, encoding).ConfigureAwait(false));

        // Every line: a read of the whole journal met one somewhere.
        Assert.IsTrue(await file.SeparateJoinedRecordsAsync(path, null, CancellationToken.None).ConfigureAwait(false));
        Assert.AreEqual(string.Concat(separated), await File.ReadAllTextAsync(path, encoding).ConfigureAwait(false));
        Assert.IsFalse(await file.SeparateJoinedRecordsAsync(path, null, CancellationToken.None).ConfigureAwait(false), "Nothing is left to repair.");
        Assert.AreEqual(string.Concat(separated), await File.ReadAllTextAsync(path, encoding).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task Append_LeavesTheEndOfAJournalOfAnotherEncodingAsItIs()
    {
        using var temp = TestTempDirectory.Create();
        var path = Path.Combine(temp.Path, "journal.jsonl");
        var before = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("{\"a\":1}\n")).ToArray();
        await File.WriteAllBytesAsync(path, before).ConfigureAwait(false);

        await new AgentSessionJournalFile().AppendLinesAsync(path, ["{\"b\":2}"], Encoding.Unicode, CancellationToken.None).ConfigureAwait(false);

        var after = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
        CollectionAssert.AreEqual(before, after[..before.Length]);
        Assert.AreEqual("{\"a\":1}\n{\"b\":2}" + Environment.NewLine, Encoding.Unicode.GetString(after.AsSpan(2)));
    }
}
