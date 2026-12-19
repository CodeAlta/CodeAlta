using System.Text;
using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Browser.Tools;
using CodeAlta.Plugin.Artifacts;
using CodeAlta.Plugin.Slides;

namespace CodeAlta.Browser.Tests;

/// <summary>
/// The board of all slides of a deck exported to one HTML file, in a real headless Chromium that opens the file from the
/// disk as its reader does: the pictures of the slides, the box that finds one, the keys, and what a frame leaves to the
/// window around it.
/// </summary>
[TestClass]
public sealed class SlidesOfflineDeckBoardTests : BrowserPageTests
{
    private const string NotesSentinel = "SPEAKER_NOTES_SENTINEL_688";
    private const int SlideCount = 40;
    // A title with what an attribute and a text must write encoded.
    private const string FirstTitle = "Q&A \"fast\" 5 < 6";

    // What the deck shows and what its board holds.
    private const string State = """
        () => {
          const root = document.documentElement, q = s => document.querySelector(s);
          const selected = q('.deck-board-cell[data-selected]'), current = q('.deck-board-cell[data-current]');
          return {
            open: root.dataset.deckBoard === 'true',
            index: window.__codealtaPresentState().index,
            hash: location.hash,
            nav: q('.deck-nav-board')?.textContent.trim() ?? null,
            selected: selected ? Number(selected.dataset.n) : -1,
            current: current ? Number(current.dataset.n) : -1,
            shown: document.querySelectorAll('.deck-board-cell:not([hidden])').length,
            count: q('.deck-board-count')?.textContent ?? null,
            focus: document.activeElement?.className ?? null,
          };
        }
        """;

    [TestMethod]
    public async Task TheBoardOfAnExportedDeck_ShowsItsSlides_AndGoesToOneByItsNumberItsTitleOrTheKeys()
    {
        await using var session = Host.NewSession();
        var deck = await ExportAsync("deck.html", """{"navigation":{"buttons":true,"address":true}}""");
        Assert.IsFalse(File.ReadAllText(deck, Encoding.UTF8).Contains(NotesSentinel, StringComparison.Ordinal), "The notes of the speaker never leave with the deck.");
        await session.OkAsync("navigate_page", $$"""{"url":"{{new Uri(deck).AbsoluteUri}}"}""");
        await session.OkAsync("resize_page", """{"width":1200,"height":800}""");

        // The deck opens on its first slide, with the position between its buttons; the board is not there until asked for.
        var start = await ReadAsync(session, State);
        Assert.AreEqual((false, 0, "1 / 40"), (start.GetProperty("open").GetBoolean(), start.GetProperty("index").GetInt32(), start.GetProperty("nav").GetString()));
        Assert.AreEqual("0", await EvalAsync(session, "() => document.querySelectorAll('.deck-board').length"));

        // G opens it on the slide that shows, with the box ready to type in.
        await session.OkAsync("press_key", """{"key":"g"}""");
        await UntilAsync(session, "document.querySelectorAll('.deck-board-copy').length > 0");
        var opened = await ReadAsync(session, State);
        Assert.IsTrue(opened.GetProperty("open").GetBoolean());
        Assert.AreEqual((SlideCount, "40 slides", 0, 0, "deck-board-find"), (opened.GetProperty("shown").GetInt32(), opened.GetProperty("count").GetString(),
            opened.GetProperty("selected").GetInt32(), opened.GetProperty("current").GetInt32(), opened.GetProperty("focus").GetString()));

        // A picture is a copy of the slide, scaled to its box: nothing in it takes the focus or is read aloud, no id is in
        // the page twice, only the slides near the visible part of the board have theirs, and nothing was loaded for them.
        var board = await ReadAsync(session, """
            () => {
              const ids = new Set();
              let twice = 0;
              for (const el of document.querySelectorAll('[id]')) { if (ids.has(el.id)) twice++; ids.add(el.id); }
              const cell = document.querySelector('.deck-board-cell'), thumb = cell.querySelector('.deck-board-thumb').getBoundingClientRect();
              const copy = cell.querySelector('.deck-board-copy'), box = copy.getBoundingClientRect();
              return {
                twice,
                ratio: Math.round(thumb.width / thumb.height * 100) / 100,
                fits: Math.abs(box.width - thumb.width) < 1.5 && Math.abs(box.height - thumb.height) < 1.5 && thumb.width > 100,
                inert: copy.inert,
                hidden: copy.getAttribute('aria-hidden'),
                text: copy.textContent.includes('Body of slide 1'),
                title: cell.querySelector('.deck-board-title').textContent,
                label: cell.getAttribute('aria-label'),
                copies: document.querySelectorAll('.deck-board-copy').length,
                last: document.querySelectorAll('#deck-board-slide-40 .deck-board-copy').length,
                loaded: performance.getEntriesByType('resource').length,
              };
            }
            """);
        Assert.AreEqual(0, board.GetProperty("twice").GetInt32());
        Assert.AreEqual(1.78, board.GetProperty("ratio").GetDouble());
        Assert.IsTrue(board.GetProperty("fits").GetBoolean());
        Assert.IsTrue(board.GetProperty("inert").GetBoolean());
        Assert.AreEqual("true", board.GetProperty("hidden").GetString());
        Assert.IsTrue(board.GetProperty("text").GetBoolean());
        Assert.AreEqual(FirstTitle, board.GetProperty("title").GetString());
        Assert.AreEqual($"Slide 1: {FirstTitle}", board.GetProperty("label").GetString());
        Assert.IsTrue(board.GetProperty("copies").GetInt32() < SlideCount, "Only the slides near the visible part of the board hold a copy.");
        Assert.AreEqual(0, board.GetProperty("last").GetInt32());
        Assert.AreEqual(0, board.GetProperty("loaded").GetInt32(), "The board loads nothing: the deck is one file.");

        // A number and Enter go to that slide, and the board leaves with its copies.
        await session.OkAsync("type_text", """{"text":"24"}""");
        var found = await ReadAsync(session, State);
        Assert.AreEqual((1, "1 of 40", 23), (found.GetProperty("shown").GetInt32(), found.GetProperty("count").GetString(), found.GetProperty("selected").GetInt32()));
        await session.OkAsync("press_key", """{"key":"Enter"}""");
        await UntilAsync(session, "document.querySelectorAll('.deck-board-copy').length === 0");
        var jumped = await ReadAsync(session, State);
        Assert.AreEqual((false, 23, "#24", "24 / 40"), (jumped.GetProperty("open").GetBoolean(), jumped.GetProperty("index").GetInt32(), jumped.GetProperty("hash").GetString(), jumped.GetProperty("nav").GetString()));

        // The position between the buttons opens it too. A part of a title keeps the slides that hold it, and Escape
        // closes the board without changing the slide.
        await EvalAsync(session, "() => { document.querySelector('.deck-nav-board').click(); return true; }");
        await session.OkAsync("type_text", """{"text":"FLEET"}""");
        var byTitle = await ReadAsync(session, State);
        Assert.AreEqual((true, 1, 29, 23), (byTitle.GetProperty("open").GetBoolean(), byTitle.GetProperty("shown").GetInt32(), byTitle.GetProperty("selected").GetInt32(), byTitle.GetProperty("current").GetInt32()));
        await session.OkAsync("press_key", """{"key":"Escape"}""");
        var closed = await ReadAsync(session, State);
        Assert.AreEqual((false, 23), (closed.GetProperty("open").GetBoolean(), closed.GetProperty("index").GetInt32()));

        // The arrows walk the grid from the slide that shows, and Enter goes to the selected one.
        await session.OkAsync("press_key", """{"key":"g"}""");
        var columns = int.Parse(await EvalAsync(session, "() => { const cells = [...document.querySelectorAll('.deck-board-cell')]; return cells.filter(cell => cell.offsetTop === cells[0].offsetTop).length; }"));
        Assert.IsTrue(columns is >= 2 and <= 10, $"columns: {columns}");
        await session.OkAsync("press_key", """{"key":"ArrowRight"}""");
        Assert.AreEqual(24, (await ReadAsync(session, State)).GetProperty("selected").GetInt32());
        await session.OkAsync("press_key", """{"key":"ArrowLeft"}""");
        await session.OkAsync("press_key", """{"key":"ArrowLeft"}""");
        await session.OkAsync("press_key", """{"key":"ArrowUp"}""");
        Assert.AreEqual(22 - columns, (await ReadAsync(session, State)).GetProperty("selected").GetInt32());
        await session.OkAsync("press_key", """{"key":"ArrowDown"}""");
        await session.OkAsync("press_key", """{"key":"ArrowDown"}""");
        await session.OkAsync("press_key", """{"key":"Enter"}""");
        var walked = await ReadAsync(session, State);
        Assert.AreEqual((false, 22 + columns, $"{23 + columns} / 40"), (walked.GetProperty("open").GetBoolean(), walked.GetProperty("index").GetInt32(), walked.GetProperty("nav").GetString()));

        // A click on a picture goes to its slide.
        await session.OkAsync("press_key", """{"key":"g"}""");
        await EvalAsync(session, "() => { document.querySelector('#deck-board-slide-3 .deck-board-thumb').click(); return true; }");
        var picked = await ReadAsync(session, State);
        Assert.AreEqual((false, 2, "#3"), (picked.GetProperty("open").GetBoolean(), picked.GetProperty("index").GetInt32(), picked.GetProperty("hash").GetString()));
    }

    [TestMethod]
    public async Task ADeckWithItsKeysOnly_HasTheBoard_AndInAFrameLeavesItToAWindowThatHasItsOwn()
    {
        await using var session = Host.NewSession();
        var deck = await ExportAsync("keys.html", null);

        // Without the buttons nothing is added under the slide, and G still opens the board.
        await session.OkAsync("navigate_page", $$"""{"url":"{{new Uri(deck).AbsoluteUri}}"}""");
        Assert.AreEqual("0", await EvalAsync(session, "() => document.querySelectorAll('.deck-nav').length"));
        await session.OkAsync("press_key", """{"key":"g"}""");
        Assert.IsTrue((await ReadAsync(session, State)).GetProperty("open").GetBoolean());
        await session.OkAsync("press_key", """{"key":"Escape"}""");
        Assert.IsFalse((await ReadAsync(session, State)).GetProperty("open").GetBoolean());

        // A window that shows the deck in a frame, as CodeAlta does in a show, and says whether it has a board of its own.
        var host = Path.Combine(Host.Folder, "host.html");
        File.WriteAllText(host, """
            <!doctype html><title>Host</title>
            <script>
              window.got = [];
              addEventListener('message', event => {
                if (!event.data || typeof event.data.type !== 'string') return;
                window.got.push(event.data.type);
                if (event.data.type === 'codealta.slides.present.state' && location.search === '?own' && !window.said) {
                  window.said = true;
                  event.source.postMessage({ type: 'codealta.slides.present.command', cmd: 'host', overview: true }, '*');
                }
              });
            </script>
            <iframe id="deck" src="keys.html" style="width:900px;height:600px;border:0"></iframe>
            """, new UTF8Encoding(false));
        const string FocusDeck = "() => { document.getElementById('deck').focus(); return true; }";
        const string GotState = "window.got.includes('codealta.slides.present.state')";
        const string AskedForBoard = "() => window.got.includes('codealta.slides.present.overview')";

        // The window has its own board: G in the frame asks the window for it, and the deck opens none.
        await session.OkAsync("navigate_page", $$"""{"url":"{{new Uri(host).AbsoluteUri}}?own"}""");
        await UntilAsync(session, $"{GotState} && window.said");
        await EvalAsync(session, FocusDeck);
        await session.OkAsync("press_key", """{"key":"g"}""");
        await UntilAsync(session, "window.got.includes('codealta.slides.present.overview')");
        Assert.IsFalse((await session.OkAsync("take_snapshot")).Contains("Find a slide", StringComparison.Ordinal));

        // The window has none: the deck shows its own in the frame, and asks for nothing.
        await session.OkAsync("navigate_page", $$"""{"url":"{{new Uri(host).AbsoluteUri}}"}""");
        await UntilAsync(session, GotState);
        await EvalAsync(session, FocusDeck);
        await session.OkAsync("press_key", """{"key":"g"}""");
        var shown = await session.OkAsync("take_snapshot");
        StringAssert.Contains(shown, "combobox \"Find a slide\"");
        StringAssert.Contains(shown, "option \"Slide 24: Sandbox and secrets\"");
        Assert.AreEqual("false", await EvalAsync(session, AskedForBoard));
    }

    // A deck of forty slides with notes on the first one, exported to one HTML file in the folder of the test.
    private async Task<string> ExportAsync(string name, string? options)
    {
        var artifacts = new ArtifactsPlugin();
        var slides = new SlidesPlugin();
        ArtifactTypeRegistration[] types =
        [
            .. artifacts.GetArtifactTypes().Select(static type => new ArtifactTypeRegistration(type, ArtifactsPlugin.Id)),
            .. slides.GetArtifactTypes().Select(static type => new ArtifactTypeRegistration(type, SlidesPlugin.Id)),
        ];
        ArtifactExporterRegistration[] exporters =
        [
            .. artifacts.GetArtifactExporters().Select(static exporter => new ArtifactExporterRegistration(exporter, ArtifactsPlugin.Id)),
            .. slides.GetArtifactExporters().Select(static exporter => new ArtifactExporterRegistration(exporter, SlidesPlugin.Id)),
        ];
        var service = new ArtifactService(new ArtifactServiceOptions { Types = () => types, Exporters = () => exporters });

        var folder = Path.Combine(Host.Folder, Path.GetFileNameWithoutExtension(name) + "-deck");
        await service.CreateAsync(new() { Folder = folder, Type = SlidesArtifactType.TypeId, Title = "Board Deck" }, CancellationToken.None);
        var deck = new StringBuilder("---\nslides: 1\ntitle: Board Deck\n---\n");
        for (var number = 1; number <= SlideCount; number++)
        {
            var title = number switch { 1 => FirstTitle, 24 => "Sandbox and secrets", 30 => "One fleet for all", _ => $"Topic {number}" };
            deck.Append(number == 1 ? "\n" : "\n---\n\n").Append($"<!-- slide id=\"s{number}\" -->\n# {title}\n\nBody of slide {number}.\n");
            if (number == 1) deck.Append($"\n::: notes\n{NotesSentinel}\n:::\n");
        }

        File.WriteAllText(Path.Combine(folder, "deck.md"), deck.ToString(), new UTF8Encoding(false));
        await service.RunOperationAsync(folder, "sync", null, null, null, CancellationToken.None);

        var output = Path.Combine(Host.Folder, name);
        if (options is null)
        {
            await service.ExportAsync(folder, "html", output, includeReview: false, exportOptions: null, consent: null, projectPath: null, CancellationToken.None);
        }
        else
        {
            using var parsed = JsonDocument.Parse(options);
            await service.ExportAsync(folder, "html", output, includeReview: false, exportOptions: parsed.RootElement, consent: null, projectPath: null, CancellationToken.None);
        }

        return output;
    }

    // What a function of the page gives back, as the JSON of its fence.
    private static async Task<string> EvalAsync(BrowserSession session, string function)
    {
        var text = await session.OkAsync("evaluate_script", $$"""{"function":"{{JsonEncodedText.Encode(function)}}"}""");
        var start = text.IndexOf("```json\n", StringComparison.Ordinal);
        Assert.IsTrue(start >= 0, text);
        start += "```json\n".Length;
        return text[start..text.IndexOf("\n```", start, StringComparison.Ordinal)];
    }

    private static async Task<JsonElement> ReadAsync(BrowserSession session, string function)
    {
        using var document = JsonDocument.Parse(await EvalAsync(session, function));
        return document.RootElement.Clone();
    }

    // Waits until an expression of the page is true: what follows a frame of the browser, as the copies of the slides do.
    private static async Task UntilAsync(BrowserSession session, string condition)
    {
        var limit = (int)TestTime.Seconds(20).TotalMilliseconds;
        var done = await EvalAsync(session, $"async () => {{ const end = Date.now() + {limit}; while (!({condition})) {{ if (Date.now() > end) return false; await new Promise(resolve => setTimeout(resolve, 25)); }} return true; }}");
        Assert.AreEqual("true", done, $"waited for {condition}");
    }
}
