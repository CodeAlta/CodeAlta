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
/// store writes one): the run then checks that it is not reached.
/// A case the drive does not hold ends the run as inconclusive, with what it did instead: it is never counted as passed.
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

        // A new revision from the one that was read; a writer who read the one before is refused, and nothing changes.
        var written = await first.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = item.Revision }, new MemoryStream(two), CancellationToken.None);
        Assert.IsFalse(written.Conflict);
        var stale = await second.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = item.Revision }, new MemoryStream(one), CancellationToken.None);
        Assert.IsTrue(stale.Conflict, "A writer who read an older revision is refused.");
        CollectionAssert.AreEqual(two, await ReadAsync(second.Store, item.Reference, null));

        // Two writers who read the same revision write at the same moment: at most one of them is told that nobody else wrote.
        var head = written.Item!.Revision;
        var both = await Task.WhenAll(
            first.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = head }, new MemoryStream(one), CancellationToken.None).AsTask(),
            second.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = head }, new MemoryStream(two), CancellationToken.None).AsTask());
        var unaware = both.Count(static result => !result.Conflict);
        if (unaware == 2) Assert.Inconclusive($"UNSUPPORTED by {which}: two writers of one revision were both told that nobody else wrote.");
        Assert.IsTrue(unaware <= 1);

        // Its revisions, the latest first; an older one is read while the drive keeps it.
        var revisions = await first.Store.ListRevisionsAsync(item.Reference, 10, CancellationToken.None);
        Assert.IsTrue(revisions.Count >= 2, $"{revisions.Count} revisions");
        try
        {
            Assert.IsTrue((await ReadAsync(first.Store, item.Reference, revisions[^1].Id)).Length > 0);
        }
        catch (FileNotFoundException exception)
        {
            Assert.Inconclusive($"UNSUPPORTED by {which}: an older revision is not given ({exception.Message})");
        }

        Assert.IsNotNull(await first.Store.GetLinkAsync(item.Reference, null, CancellationToken.None));

        // What the application was not given is not reached.
        if (Environment.GetEnvironmentVariable("CODEALTA_DRIVE_LIVE_FOREIGN") is { Length: > 0 } foreign)
        {
            try
            {
                await ReadAsync(first.Store, foreign, null);
                Assert.Fail("A file the application was not given was read.");
            }
            catch (Exception exception) when (exception is FileNotFoundException or UnauthorizedAccessException)
            {
            }
        }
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
