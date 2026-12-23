using System.Text.Json;
using CodeAlta.Desktop.Rpc;
using NeoAstra;
using NeoAstra.Desktop;
using NeoAstra.Desktop.Clipboard;
using NeoAstra.Desktop.Dialogs;
using NeoAstra.Desktop.DragDrop;

namespace CodeAlta.Desktop.Tests;

/// <summary>
/// The files and folders dropped from the file manager where the host gets the drop and the page does not (Linux and
/// Windows): NeoAstra's broker gives tokens, CodeAlta tells the page of the window where they were dropped, and the page
/// reads the content of each file once. Also the dialogs that a desktop does not have, which are never silent.
/// </summary>
[TestClass]
public sealed class DesktopFileDropsTests
{
    private static readonly NeoPluginOwner Owner = NeoPluginOwner.DocumentSession("document-1");

    [TestMethod]
    public async Task Paste_IgnoresPlainTextPaths_AndOffersNativeFilesOnceWithoutPaths()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Folder();
        try
        {
            var first = Path.Combine(root, "first file.txt");
            var second = Path.Combine(root, "second.txt");
            await File.WriteAllTextAsync(first, "one");
            await File.WriteAllTextAsync(second, "two");
            var clipboard = new NeoFakeClipboard();
            var service = new DesktopShellService { Drops = new(), Clipboard = clipboard };
            await clipboard.WriteAsync(NeoClipboardFormat.Text, System.Text.Encoding.UTF8.GetBytes(first), CancellationToken.None);
            Assert.IsEmpty((await service.PasteFilesAsync(new(), CancellationToken.None)).Files);
            var paths = JsonSerializer.SerializeToUtf8Bytes(new[] { first, root, "//remote.example/share/evil.txt", second });
            await clipboard.WriteAsync(NeoClipboardFormat.FileList, paths, CancellationToken.None);
            var response = await service.PasteFilesAsync(new(), CancellationToken.None);
            Assert.IsFalse(response.IsImage);
            var files = response.Files;
            CollectionAssert.AreEqual(new[] { "first file.txt", "second.txt" }, files.Select(file => file.Name).ToArray());
            Assert.AreEqual(Convert.ToBase64String("one"u8), (await service.Drops.ReadAsync(files[0].Id, CancellationToken.None)).Base64);
            Assert.AreEqual("not_found", (await service.Drops.ReadAsync(files[0].Id, CancellationToken.None)).Status);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task Paste_OffersAClipboardImageOnce_WhenTheClipboardHoldsNoFiles()
    {
        // Arrange
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
        var clipboard = new NeoFakeClipboard();
        var service = new DesktopShellService { Drops = new(), Clipboard = clipboard };
        await clipboard.WriteAsync(NeoClipboardFormat.Png, png, CancellationToken.None);

        // Act
        var response = await service.PasteFilesAsync(new(), CancellationToken.None);
        var files = response.Files;
        var read = await service.Drops!.ReadAsync(files.Single().Id, CancellationToken.None);
        var readAgain = await service.Drops.ReadAsync(files.Single().Id, CancellationToken.None);

        // Assert
        Assert.IsTrue(response.IsImage);
        Assert.AreEqual(DesktopShellService.PastedImageName, files[0].Name);
        Assert.AreEqual(png.Length, files[0].Size);
        Assert.AreEqual("ok", read.Status);
        Assert.AreEqual("image/png", read.MediaType);
        Assert.AreEqual(Convert.ToBase64String(png), read.Base64);
        Assert.AreEqual("not_found", readAgain.Status);
        var wire = JsonSerializer.Serialize(response, DesktopJsonContext.Default.DesktopShellPasteFilesResponse);
        StringAssert.Contains(wire, "\"isImage\":true");
    }

    [TestMethod]
    public async Task Paste_PrefersNativeFilesToImages_AndKeepsTheImageFilename()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Folder();
        try
        {
            var path = Path.Combine(root, "image.png");
            byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
            await File.WriteAllBytesAsync(path, png);
            var formats = new List<NeoClipboardFormat>();
            var clipboard = new StubClipboard(format =>
            {
                formats.Add(format);
                return NeoDesktopResult<byte[]>.Success(format == NeoClipboardFormat.FileList
                    ? JsonSerializer.SerializeToUtf8Bytes(new[] { path }) : png);
            });
            var service = new DesktopShellService { Drops = new(), Clipboard = clipboard };

            var response = await service.PasteFilesAsync(new(), CancellationToken.None);

            Assert.IsFalse(response.IsImage, "A named image file is not an unnamed clipboard image.");
            Assert.AreEqual("image.png", response.Files.Single().Name);
            CollectionAssert.AreEqual(new[] { NeoClipboardFormat.FileList }, formats);
            Assert.AreEqual(Convert.ToBase64String(png), (await service.Drops.ReadAsync(response.Files[0].Id, CancellationToken.None)).Base64);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task Paste_ReadsPngAfterAnEmptyOrUnreadableFileList()
    {
        foreach (var fileList in new[]
        {
            NeoDesktopResult<byte[]>.Failure(NeoDesktopStatus.NotFound),
            NeoDesktopResult<byte[]>.Failure(NeoDesktopStatus.Unsupported),
            NeoDesktopResult<byte[]>.Success("[]"u8.ToArray()),
            NeoDesktopResult<byte[]>.Success("not-json"u8.ToArray()),
        })
        {
            var formats = new List<NeoClipboardFormat>();
            byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
            var clipboard = new StubClipboard(format =>
            {
                formats.Add(format);
                return format == NeoClipboardFormat.FileList ? fileList : NeoDesktopResult<byte[]>.Success(png);
            });
            var service = new DesktopShellService { Drops = new(), Clipboard = clipboard };

            var response = await service.PasteFilesAsync(new(), CancellationToken.None);

            Assert.IsTrue(response.IsImage);
            Assert.HasCount(1, response.Files);
            CollectionAssert.AreEqual(new[] { NeoClipboardFormat.FileList, NeoClipboardFormat.Png }, formats);
        }
    }

    [TestMethod]
    public async Task Paste_IgnoresClipboardImageContentThatIsNotAPng()
    {
        foreach (var content in new byte[][]
        {
            [],
            "GIF89a"u8.ToArray(),
            "not a PNG"u8.ToArray(),
            [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A],
        })
        {
            var clipboard = new StubClipboard(_ => NeoDesktopResult<byte[]>.Success(content));
            var service = new DesktopShellService { Drops = new(), Clipboard = clipboard };

            var response = await service.PasteFilesAsync(new(), CancellationToken.None);

            Assert.IsFalse(response.IsImage);
            Assert.IsEmpty(response.Files);
        }
    }

    [TestMethod]
    public async Task TakeContent_KeepsPendingImagesForDifferentComposers()
    {
        // Arrange
        var drops = new DesktopFileDrops();

        // Act
        var older = drops.TakeContent("image.png", [1]);
        var newer = drops.TakeContent("image.png", [2]);

        // Assert
        Assert.AreEqual(Convert.ToBase64String([1]), (await drops.ReadAsync(older.Id, CancellationToken.None)).Base64);
        Assert.AreEqual(Convert.ToBase64String([2]), (await drops.ReadAsync(newer.Id, CancellationToken.None)).Base64);
        Assert.AreEqual("not_found", (await drops.ReadAsync(older.Id, CancellationToken.None)).Status);
        Assert.AreEqual("not_found", (await drops.ReadAsync(newer.Id, CancellationToken.None)).Status);
    }

    [TestMethod]
    public async Task TakeContent_ExpiresUnreadImages()
    {
        var time = new ManualTime();
        var drops = new DesktopFileDrops(time);
        var image = drops.TakeContent("image.png", [1]);

        time.Now += DesktopFileDrops.Lifetime;

        Assert.AreEqual("not_found", (await drops.ReadAsync(image.Id, CancellationToken.None)).Status);
    }

    [TestMethod]
    public async Task TakeContent_BoundsPendingBytesByEvictingTheOldestImage()
    {
        var drops = new DesktopFileDrops();
        var content = new byte[DesktopFileDrops.MaximumFileBytes];
        var oldest = drops.TakeContent("oldest.png", content);
        var kept = drops.TakeContent("kept.png", [1]);
        var fullImages = DesktopFileDrops.MaximumPendingContentBytes / content.Length;
        for (var index = 1; index < fullImages; index++) drops.TakeContent("image.png", content);
        var remaining = DesktopFileDrops.MaximumPendingContentBytes - fullImages * content.Length;
        drops.TakeContent("newest.png", new byte[remaining + 1]);

        Assert.AreEqual("not_found", (await drops.ReadAsync(oldest.Id, CancellationToken.None)).Status);
        Assert.AreEqual(Convert.ToBase64String([1]), (await drops.ReadAsync(kept.Id, CancellationToken.None)).Base64);
    }

    [TestMethod]
    public async Task TakeContent_OversizedImagesDoNotEvictPendingImages()
    {
        var drops = new DesktopFileDrops();
        var kept = drops.TakeContent("kept.png", [1]);
        var oversized = new byte[DesktopFileDrops.MaximumFileBytes + 1];
        // More than the content budget in rejected images must not displace a readable pending image.
        var count = DesktopFileDrops.MaximumPendingContentBytes / oversized.Length + 1;
        var refused = drops.TakeContent("large.png", oversized);
        for (var index = 1; index < count; index++) refused = drops.TakeContent("large.png", oversized);

        Assert.AreEqual(oversized.Length, refused.Size);
        Assert.AreEqual(new DesktopShellDroppedFileResponse("too_large", "large.png", null, null),
            await drops.ReadAsync(refused.Id, CancellationToken.None));
        Assert.AreEqual("not_found", (await drops.ReadAsync(refused.Id, CancellationToken.None)).Status);
        Assert.AreEqual(Convert.ToBase64String([1]), (await drops.ReadAsync(kept.Id, CancellationToken.None)).Base64);
    }

    [TestMethod]
    public async Task Paste_RejectsMissingServicesMalformedPayloadsRemotePathsAndExcessItems()
    {
        Assert.IsEmpty((await new DesktopShellService().PasteFilesAsync(new(), CancellationToken.None)).Files);
        Assert.IsEmpty((await new DesktopShellService { Clipboard = new NeoFakeClipboard() }.PasteFilesAsync(new(), CancellationToken.None)).Files);

        var throwing = new StubClipboard(_ => throw new InvalidOperationException("No GTK display"));
        Assert.IsEmpty((await new DesktopShellService { Drops = new(), Clipboard = throwing }.PasteFilesAsync(new(), CancellationToken.None)).Files);

        var malformed = new StubClipboard(_ => NeoDesktopResult<byte[]>.Success("not-json"u8.ToArray()));
        Assert.IsEmpty((await new DesktopShellService { Drops = new(), Clipboard = malformed }.PasteFilesAsync(new(), CancellationToken.None)).Files);

        var nonLocal = new StubClipboard(_ => NeoDesktopResult<byte[]>.Success(
            JsonSerializer.SerializeToUtf8Bytes(new[] { "//remote/share/a.txt", "relative/b.txt", @"C:\temp\c.txt" })));
        Assert.IsEmpty((await new DesktopShellService { Drops = new(), Clipboard = nonLocal }.PasteFilesAsync(new(), CancellationToken.None)).Files);

        var tooMany = new StubClipboard(_ => NeoDesktopResult<byte[]>.Success(
            JsonSerializer.SerializeToUtf8Bytes(Enumerable.Range(0, DesktopFileDrops.MaximumPendingFiles + 1).Select(index => $"/tmp/{index}.txt").ToArray())));
        Assert.IsEmpty((await new DesktopShellService { Drops = new(), Clipboard = tooMany }.PasteFilesAsync(new(), CancellationToken.None)).Files);

        var wire = JsonSerializer.Serialize(new DesktopShellPasteFilesResponse([new("0123456789abcdef0123456789abcdef", "a.txt", 3)]),
            DesktopJsonContext.Default.DesktopShellPasteFilesResponse);
        StringAssert.Contains(wire, "\"files\":[{\"id\":\"0123456789abcdef0123456789abcdef\",\"name\":\"a.txt\",\"size\":3}]");
    }

    private sealed class StubClipboard(Func<NeoClipboardFormat, NeoDesktopResult<byte[]>> read) : INeoClipboard
    {
        public NeoCapabilityInfo Support { get; } = new(NeoSupportLevel.Emulated, 1, 0, "Stub clipboard.");
        public ValueTask<NeoDesktopResult<byte[]>> ReadAsync(NeoClipboardFormat format, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(read(format));
        public ValueTask<NeoDesktopStatus> WriteAsync(NeoClipboardFormat format, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(NeoDesktopStatus.Unsupported);
        public ValueTask<NeoDesktopStatus> ClearAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(NeoDesktopStatus.Unsupported);
    }

    [TestMethod]
    public async Task Drop_TellsThePageOfItsView_TheFoldersByPath_AndTheFilesByAnIdReadOnce()
    {
        var root = Folder();
        try
        {
            var notes = Path.Combine(root, "notes.txt");
            await File.WriteAllTextAsync(notes, "hello");
            var png = Path.Combine(root, "shot.png");
            await File.WriteAllBytesAsync(png, [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 0, 0, 0, 1, 0, 0, 0, 1, 8, 6, 0, 0, 0]);
            var docs = Directory.CreateDirectory(Path.Combine(root, "docs")).FullName;

            var drops = new DesktopFileDrops();
            var published = new List<(string Label, DesktopShellDrop Drop)>();
            await using var broker = new NeoDragDropBroker(new NeoFileScope([root]));
            using var following = drops.Follow(broker, (label, drop) => published.Add((label, drop)), pageGetsDrops: false, scaleOf: _ => 1.5, zoom: () => 1.25);
            var brokered = broker.BrokerInbound("main", "window-main", new NeoPoint(300, 150),
                [(NeoDragDataKind.File, notes), (NeoDragDataKind.File, docs), (NeoDragDataKind.File, png), (NeoDragDataKind.Text, "not a file")], Owner);
            Assert.AreEqual(NeoDesktopStatus.Success, brokered.Status);

            var (label, drop) = published.Single();
            Assert.AreEqual("main", label, "The drop goes to the page of the view it was dropped on.");
            CollectionAssert.AreEqual(new[] { docs }, drop.Folders.ToArray(), "A folder is attached by its path, as with Add folder….");
            CollectionAssert.AreEqual(new[] { "notes.txt", "shot.png" }, drop.Files.Select(static file => file.Name).ToArray());
            CollectionAssert.AreEqual(new[] { 5, 29 }, drop.Files.Select(static file => file.Size).ToArray());
            Assert.IsTrue(drop.Files.All(file => file.Id.Length == 32 && !file.Id.Contains(root, StringComparison.Ordinal)), "The page names a file by an id, never by its path.");
            var wire = JsonSerializer.Serialize(new DesktopShellEvent("files-dropped", 0) { Drop = drop with { Folders = [] } }, DesktopJsonContext.Default.DesktopShellEvent);
            Assert.IsFalse(wire.Contains("notes.txt\"", StringComparison.Ordinal) && wire.Contains(Path.GetFileName(root), StringComparison.Ordinal), "No path of a file reaches the page.");

            var text = await drops.ReadAsync(drop.Files[0].Id, CancellationToken.None);
            Assert.AreEqual(new DesktopShellDroppedFileResponse("ok", "notes.txt", "text/plain", Convert.ToBase64String("hello"u8)), text);
            Assert.AreEqual("image/png", (await drops.ReadAsync(drop.Files[1].Id, CancellationToken.None)).MediaType, "An image keeps its type: the page converts it as a dropped image.");
            Assert.AreEqual("not_found", (await drops.ReadAsync(drop.Files[0].Id, CancellationToken.None)).Status, "A dropped file is read once.");
            Assert.AreEqual("not_found", (await drops.ReadAsync("0123456789abcdef0123456789abcdef", CancellationToken.None)).Status);
            Assert.AreEqual("not_found", (await drops.ReadAsync(null, CancellationToken.None)).Status);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task Drop_WherePageGetsItAlready_IsNotAttachedTwice_AndADropWithoutFilesTellsNothing()
    {
        var root = Folder();
        try
        {
            var notes = Path.Combine(root, "notes.txt");
            await File.WriteAllTextAsync(notes, "hello");
            var published = new List<DesktopShellDrop>();
            await using var broker = new NeoDragDropBroker(new NeoFileScope([root]));
            // macOS gives the drop to the page (dataTransfer.files) and to the host: the page attaches it.
            using (new DesktopFileDrops().Follow(broker, (_, drop) => published.Add(drop), pageGetsDrops: true, scaleOf: _ => 1, zoom: () => 1))
                broker.BrokerInbound("main", null, new NeoPoint(1, 1), [(NeoDragDataKind.File, notes)], Owner);
            Assert.AreEqual(0, published.Count);

            using (new DesktopFileDrops().Follow(broker, (_, drop) => published.Add(drop), pageGetsDrops: false, scaleOf: _ => 1, zoom: () => 1))
                broker.BrokerInbound("main", null, new NeoPoint(1, 1), [(NeoDragDataKind.Text, "text"), (NeoDragDataKind.Url, "https://codealta.io/")], Owner);
            Assert.AreEqual(0, published.Count, "Text and links are not files to attach.");

            var drops = new DesktopFileDrops();
            var following = drops.Follow(broker, (_, drop) => published.Add(drop), pageGetsDrops: false, scaleOf: _ => 1, zoom: () => 1);
            following.Dispose();
            broker.BrokerInbound("main", null, new NeoPoint(1, 1), [(NeoDragDataKind.File, notes)], Owner);
            Assert.AreEqual(0, published.Count, "A disposed follower takes no more drops.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    // GTK gives the point in logical units of the view, which the zoom of the page enlarges.
    [DataRow(false, 300, 150, 1.5, 1.25, 240, 120)]
    // Windows gives it in pixels of the display: the scale of the window, then the zoom.
    [DataRow(true, 300, 150, 1.5, 1.25, 160, 80)]
    [DataRow(true, 300, 150, 1, 1, 300, 150)]
    public void PagePoint_IsInCssPixelsOfThePage(bool physical, int x, int y, double scale, double zoom, double expectedX, double expectedY)
    {
        var (pageX, pageY) = DesktopFileDrops.PagePoint(new NeoPoint(x, y), physical ? scale : 1, zoom);
        Assert.AreEqual(expectedX, pageX, 0.001);
        Assert.AreEqual(expectedY, pageY, 0.001);
        // A scale or a zoom that is not known counts as 1.
        Assert.AreEqual((x, y), ((int)DesktopFileDrops.PagePoint(new NeoPoint(x, y), double.NaN, 0).X, (int)DesktopFileDrops.PagePoint(new NeoPoint(x, y), double.NaN, 0).Y));
    }

    [TestMethod]
    public async Task DroppedFile_LargerThanAnAttachment_IsRefused_AndOneThatWentAwayHasFailed()
    {
        var root = Folder();
        try
        {
            var large = Path.Combine(root, "large.bin");
            await using (var stream = File.Create(large)) stream.SetLength(DesktopFileDrops.MaximumFileBytes + 1);
            var gone = Path.Combine(root, "gone.txt");
            await File.WriteAllTextAsync(gone, "soon gone");
            var drop = new DesktopFileDrops().Take(10, 20, [large, gone, Path.Combine(root, "missing.txt")])!;
            Assert.AreEqual(2, drop.Files.Length, "A path that does not exist is not offered.");
            File.Delete(gone);
            var drops = new DesktopFileDrops();
            drop = drops.Take(10, 20, [large])!;
            Assert.AreEqual(new DesktopShellDroppedFileResponse("too_large", "large.bin", null, null), await drops.ReadAsync(drop.Files[0].Id, CancellationToken.None));
            await File.WriteAllTextAsync(gone, "back");
            drop = drops.Take(10, 20, [gone])!;
            File.Delete(gone);
            Assert.AreEqual(new DesktopShellDroppedFileResponse("failed", "gone.txt", null, null), await drops.ReadAsync(drop.Files[0].Id, CancellationToken.None));
            Assert.IsNull(drops.Take(10, 20, [Path.Combine(root, "missing.txt")]), "A drop with nothing to attach tells the page nothing.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // A file that grows after its length was read (a log being written) is read to its end: never a prefix that looks
    // whole, and never more than an attachment.
    [TestMethod]
    public async Task DroppedFile_ThatGrowsWhileItIsRead_IsReadToItsEnd_OrRefusedPastAnAttachment()
    {
        var root = Folder();
        try
        {
            var log = Path.Combine(root, "build.log");
            await File.WriteAllTextAsync(log, "hello");
            var grown = "hello, then the rest of the log"u8.ToArray();
            var content = grown;
            var drops = new DesktopFileDrops(open: _ => new GrowingStream(content, observedLength: 5));

            var drop = drops.Take(0, 0, [log])!;
            Assert.AreEqual(
                new DesktopShellDroppedFileResponse("ok", "build.log", "text/plain", Convert.ToBase64String(grown)),
                await drops.ReadAsync(drop.Files[0].Id, CancellationToken.None));

            content = new byte[DesktopFileDrops.MaximumFileBytes + 1];
            drop = drops.Take(0, 0, [log])!;
            Assert.AreEqual(
                new DesktopShellDroppedFileResponse("too_large", "build.log", null, null),
                await drops.ReadAsync(drop.Files[0].Id, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // A file whose length, read when it is opened, is shorter than what it holds once read: it grew in between.
    private sealed class GrowingStream(byte[] content, long observedLength) : MemoryStream(content, writable: false)
    {
        public override long Length => observedLength;
    }

    [TestMethod]
    public async Task DroppedFiles_ExpireAndAreBounded()
    {
        var root = Folder();
        try
        {
            var notes = Path.Combine(root, "notes.txt");
            await File.WriteAllTextAsync(notes, "hello");
            var time = new ManualTime();
            var drops = new DesktopFileDrops(time);
            var first = drops.Take(0, 0, [notes])!.Files[0].Id;
            time.Now += DesktopFileDrops.Lifetime + TimeSpan.FromSeconds(1);
            Assert.AreEqual("not_found", (await drops.ReadAsync(first, CancellationToken.None)).Status, "A drop the page did not read in time is forgotten.");
            var ids = Enumerable.Range(0, DesktopFileDrops.MaximumPendingFiles + 1).Select(_ => drops.Take(0, 0, [notes])!.Files[0].Id).ToArray();
            Assert.AreEqual("not_found", (await drops.ReadAsync(ids[0], CancellationToken.None)).Status, "The oldest file goes when too many wait.");
            Assert.AreEqual("ok", (await drops.ReadAsync(ids[^1], CancellationToken.None)).Status);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ReadDroppedFile_OverRpc_AnswersWithoutAShell()
    {
        var response = await new DesktopShellService().ReadDroppedFileAsync(new("0123456789abcdef0123456789abcdef"), CancellationToken.None);
        Assert.AreEqual("unavailable", response.Status);
        var wire = JsonSerializer.Serialize(new DesktopShellEvent("files-dropped", 0) { Drop = new(15, 2, ["/home/me/docs"], [new("0123456789abcdef0123456789abcdef", "a.txt", 3)]) },
            DesktopJsonContext.Default.DesktopShellEvent);
        StringAssert.Contains(wire, "\"drop\":{\"x\":15,\"y\":2,\"folders\":[\"/home/me/docs\"],\"files\":[{\"id\":\"0123456789abcdef0123456789abcdef\",\"name\":\"a.txt\",\"size\":3}]}");
        Assert.IsFalse(JsonSerializer.Serialize(new DesktopShellEvent("confirm-close", 0), DesktopJsonContext.Default.DesktopShellEvent).Contains("drop", StringComparison.Ordinal),
            "The other notices carry no drop.");
    }

    [TestMethod]
    public async Task FileChooser_WithoutADialogOnThisDesktop_SaysSo_AndAFailedDialogToo()
    {
        var request = new NeoFileChooserRequest([], AllowsMultipleSelection: true);
        var problems = new List<string>();
        Assert.AreEqual(NeoDecisionAction.Cancel, (await DesktopFileChooser.ChooseAsync(null, null, request, problems.Add)).Action);
        var dialogs = new NeoFakeDialogs();
        dialogs.Enqueue(NeoDesktopResult<IReadOnlyList<string>>.Failure(NeoDesktopStatus.Unsupported));
        dialogs.Enqueue(NeoDesktopResult<IReadOnlyList<string>>.Failure(NeoDesktopStatus.Failed, "portal"));
        dialogs.Enqueue(NeoDesktopResult<IReadOnlyList<string>>.Failure(NeoDesktopStatus.Canceled));
        foreach (var _ in Enumerable.Range(0, 3))
            Assert.AreEqual(NeoDecisionAction.Cancel, (await DesktopFileChooser.ChooseAsync(null, dialogs, request, problems.Add)).Action);
        // An empty queue makes the fake dialog throw, as a dialog that could not be shown.
        Assert.AreEqual(NeoDecisionAction.Cancel, (await DesktopFileChooser.ChooseAsync(null, dialogs, request, problems.Add)).Action);
        CollectionAssert.AreEqual(new[] { "unavailable", "unavailable", "failed", "failed" }, problems, "A cancel of the user says nothing; a missing or failed dialog is never silent.");
    }

    [TestMethod]
    public void DialogProblem_GoesToThePageOfItsWindow()
    {
        var wire = JsonSerializer.Serialize(new DesktopShellEvent("dialog-problem", 0) { Dialog = "files", Problem = "unavailable" }, DesktopJsonContext.Default.DesktopShellEvent);
        StringAssert.Contains(wire, "\"dialog\":\"files\"");
        StringAssert.Contains(wire, "\"problem\":\"unavailable\"");
    }

    private static string Folder() => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-drops-" + Guid.NewGuid().ToString("N"))).FullName;

    private sealed class ManualTime : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
