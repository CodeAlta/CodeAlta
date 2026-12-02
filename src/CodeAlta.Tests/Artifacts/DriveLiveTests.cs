using System.Security.Cryptography;
using CodeAlta.Catalog.Secrets;
using CodeAlta.Plugin.ArtifactDrives;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests.Artifacts;

/// <summary>
/// The stores of the drives against the services themselves, run by hand before a release: skipped unless
/// <c>CODEALTA_DRIVE_LIVE</c> names a store (<c>google-drive</c> or <c>microsoft-365</c>) and
/// <c>CODEALTA_DRIVE_LIVE_STATE</c> the folder that holds its sign-in (the folder of the drive plugin of a profile in
/// which the user ran <c>alta artifact store connect</c>, with a build that is registered at the provider). Run it once
/// with a personal account and once with a work account of each drive. It signs nobody in and opens no browser. Each
/// run leaves one small zip named <c>live-…</c> in the drive, which a store has no way to remove.
/// <c>CODEALTA_DRIVE_LIVE_FOREIGN</c> can name a file of the drive the application was not given (its reference, as the
/// store writes one): the run then checks that it is not reached, and that the sign-in still reads its own file.
/// The zips it writes are bytes drawn at random, not artifacts: a store keeps bytes, and the host is what reads an archive.
/// A case the drive does not hold, or that could not be tried, ends the run as inconclusive once everything else was
/// tried, with what happened instead: it is never counted as passed.
/// </summary>
[TestClass]
public sealed class DriveLiveTests
{
    [TestMethod]
    public async Task ADrive_KeepsAnArtifact_RefusesAStaleWrite_AndReachesOnlyWhatItWasGiven()
    {
        var which = Environment.GetEnvironmentVariable("CODEALTA_DRIVE_LIVE");
        var state = Environment.GetEnvironmentVariable("CODEALTA_DRIVE_LIVE_STATE");
        if (string.IsNullOrWhiteSpace(which) || string.IsNullOrWhiteSpace(state))
        {
            Assert.Inconclusive("Set CODEALTA_DRIVE_LIVE to google-drive or microsoft-365, and CODEALTA_DRIVE_LIVE_STATE to the folder of its sign-in.");
            return;
        }

        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromMinutes(5) };
        using var first = Open(which, state, http);
        using var second = Open(which, state, http);
        var status = await first.Store.GetStatusAsync(CancellationToken.None);
        if (!status.Ready) Assert.Inconclusive($"The store is not ready: {status.Message}");

        var one = RandomNumberGenerator.GetBytes(2048);
        var two = RandomNumberGenerator.GetBytes(3072);
        var name = $"live-{DateTime.UtcNow:yyyyMMddHHmmss}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3))}";

        // A new artifact, which is listed and read back; the same name again is no second one.
        var created = await first.Store.WriteAsync(new ArtifactStoreWrite { Name = name, Title = "A live test of CodeAlta" }, new MemoryStream(one), CancellationToken.None);
        Assert.IsFalse(created.Conflict);
        var item = created.Item!;
        Assert.IsNotNull(item.Revision);
        Assert.IsTrue((await first.Store.ListAsync(null, CancellationToken.None)).Any(listed => listed.Reference == item.Reference), "The artifact is listed.");
        Assert.IsTrue((await first.Store.WriteAsync(new ArtifactStoreWrite { Name = name }, new MemoryStream(two), CancellationToken.None)).Conflict, "The same name again is refused.");
        CollectionAssert.AreEqual(one, await ReadAsync(first.Store, item.Reference, null));

        Assert.IsNotNull(await first.Store.GetLinkAsync(item.Reference, null, CancellationToken.None));
        // (Where a drive keeps an older revision only when it is asked to, it is asked to keep this one.)
        await first.Store.PinRevisionAsync(item.Reference, item.Revision!, CancellationToken.None);

        // What the application was not given is not reached: the drive says there is no such thing, or refuses it. (An
        // answer that the sign-in ended would say nothing of the file, and is a failure here.)
        if (Environment.GetEnvironmentVariable("CODEALTA_DRIVE_LIVE_FOREIGN") is { Length: > 0 } foreign)
        {
            try
            {
                await ReadAsync(first.Store, foreign, null);
                Assert.Fail("A file the application was not given was read.");
            }
            catch (FileNotFoundException)
            {
            }
            catch (UnauthorizedAccessException exception) when (!exception.Message.Contains("no longer takes the sign-in", StringComparison.Ordinal))
            {
            }

            // (The sign-in still reads what it was given: the refusal above was of that file.)
            CollectionAssert.AreEqual(one, await ReadAsync(first.Store, item.Reference, null));
        }

        // A new revision from the one that was read; a writer who read the one before is refused, and nothing changes.
        var written = await first.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = item.Revision }, new MemoryStream(two), CancellationToken.None);
        Assert.IsFalse(written.Conflict);
        var stale = await second.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = item.Revision }, new MemoryStream(one), CancellationToken.None);
        Assert.IsTrue(stale.Conflict, "A writer who read an older revision is refused.");
        CollectionAssert.AreEqual(two, await ReadAsync(second.Store, item.Reference, null));

        // What the drive does not hold is told at the end, once everything else was tried: the run is then inconclusive.
        var unsupported = new List<string>();

        // Two writers who read the same revision write at the same moment: at most one of them is told that nobody
        // else wrote. (A drive may refuse one of them outright, as a file that is being written: that is no answer.)
        var head = written.Item!.Revision;
        var three = RandomNumberGenerator.GetBytes(4096);
        async Task<bool?> WriteAsync(IArtifactStore store, byte[] bytes)
        {
            try
            {
                return !(await store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = head }, new MemoryStream(bytes), CancellationToken.None)).Conflict;
            }
            catch (IOException)
            {
                return null;
            }
        }

        var both = await Task.WhenAll(WriteAsync(first.Store, one), WriteAsync(second.Store, three));
        var unaware = both.Count(static alone => alone == true);
        if (unaware == 2) unsupported.Add("two writers of one revision were both told that nobody else wrote");
        else if (unaware == 0) unsupported.Add($"neither of two writers of one revision was told that it wrote ({string.Join(", ", both.Select(static alone => alone is null ? "failed" : "conflict"))}): the case was not tried");

        // Its revisions, the latest first; the first one is read again, with its bytes, while the drive keeps it.
        try
        {
            var revisions = await first.Store.ListRevisionsAsync(item.Reference, 10, CancellationToken.None);
            if (revisions.Count < 2) unsupported.Add($"{revisions.Count} revision(s) are listed after several writes");
            else CollectionAssert.AreEqual(one, await ReadAsync(first.Store, item.Reference, revisions[^1].Id), "The first revision holds what was first written.");
        }
        catch (Exception exception) when (exception is FileNotFoundException or UnauthorizedAccessException)
        {
            unsupported.Add($"the revisions are not given ({exception.Message})");
        }

        if (unsupported.Count > 0) Assert.Inconclusive($"UNSUPPORTED by {which}: {string.Join("; ", unsupported)}.");
    }

    private static async Task<byte[]> ReadAsync(IArtifactStore store, string reference, string? revision)
    {
        using var bytes = new MemoryStream();
        await store.ReadAsync(reference, revision, bytes, CancellationToken.None);
        return bytes.ToArray();
    }

    // A store over the sign-in a person made before: no browser is opened here.
    private static Live Open(string which, string state, HttpClient http)
    {
        var oauth = new DriveOAuth(http, static _ => false);
        static ISecretProtector Protection(string? kind, string folder) => kind is null ? LocalSecretStore.ForThisMachine(folder) : LocalSecretStore.ForKind(kind, folder);
        switch (which)
        {
            case GoogleDriveArtifactStore.StoreId:
            {
                var account = new DriveAccount(GoogleDriveArtifactStore.Client(), oauth, () => state, "google-drive.bin", Protection);
                return new(account, new GoogleDriveArtifactStore(new DriveHttp(http, account), null));
            }

            case Microsoft365ArtifactStore.StoreId:
            {
                var account = new DriveAccount(Microsoft365ArtifactStore.Client(), oauth, () => state, "microsoft-365.bin", Protection);
                return new(account, new Microsoft365ArtifactStore(new DriveHttp(http, account)));
            }

            default:
                throw new AssertInconclusiveException($"CODEALTA_DRIVE_LIVE names no store of a drive: {which}.");
        }
    }

    private sealed record Live(DriveAccount Account, IArtifactStore Store) : IDisposable
    {
        public void Dispose() => Account.Dispose();
    }
}
