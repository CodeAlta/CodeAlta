using System.Text;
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

    [TestMethod]
    public async Task SeparateJoinedRecords_GivesTheWholeRecordALineOfItsOwn_AndLeavesEveryOtherLine()
    {
        using var temp = TestTempDirectory.Create();
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        // A record that holds objects with a type of their own, and text that looks like the start of a record.
        const string Whole = "{\"$type\":\"raw\",\"raw\":{\"parts\":[{\"$type\":\"text\",\"value\":\"é {\\\"$type\\\":\\\"x\\\"}\"}]},\"sessionId\":\"s\"}";
        const string Cut = "{\"$type\":\"raw\",\"raw\":{\"parts\":[{\"$type\":\"text\",\"value\":\"a\"},{\"$type\":\"te";
        var zeros = new string('\0', 300);
        string[] lines =
        [
            Whole + "\n",
            Cut + Whole + "\r\n",
            "{broken\n",
            zeros + Whole + "\n",
            "no record {\"$type\":\"x\" ends this line\n",
            Cut,
        ];
        string[] separated =
        [
            lines[0],
            new string(' ', Cut.Length - 1) + "\n" + Whole + "\r\n",
            lines[2],
            new string(' ', zeros.Length - 1) + "\n" + Whole + "\n",
            lines[4],
            lines[5],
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
