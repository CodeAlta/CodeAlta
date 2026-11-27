using CodeAlta.Artifacts;

namespace CodeAlta.Tests.Artifacts;

[TestClass]
public sealed class ArtifactOriginSecretTests
{
    [TestMethod]
    public async Task TheSecretOfAProfile_IsMadeOnce_AndReadByEveryCodeAltaOfTheProfile()
    {
        var home = Path.Combine(Path.GetTempPath(), "codealta-artifact-secret-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Several CodeAlta that start together: one of them makes the secret, and all read the same.
            var read = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => ArtifactOriginSecret.LoadOrCreate(home))));

            Assert.AreEqual(ArtifactOriginSecret.Length, read[0].Length);
            foreach (var secret in read) CollectionAssert.AreEqual(read[0], secret);
            CollectionAssert.AreEqual(read[0], File.ReadAllBytes(ArtifactOriginSecret.PathOf(home)));
            Assert.AreEqual(Path.Combine(home, "artifacts", "origin.key"), ArtifactOriginSecret.PathOf(home));
            if (!OperatingSystem.IsWindows())
                Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(ArtifactOriginSecret.PathOf(home)), "The secret is the user's alone.");
            // Nothing it was written through stays beside it.
            Assert.IsFalse(Directory.EnumerateFiles(Path.Combine(home, "artifacts"), "origin.key.new-*").Any());
            // It makes origins as long as it is; another profile has others.
            Assert.AreEqual(ArtifactOrigin.Length, ArtifactOrigin.Compute(read[0], home).Length);
            Assert.AreNotEqual(ArtifactOrigin.Compute(read[0], home), ArtifactOrigin.Compute(ArtifactOriginSecret.LoadOrCreate(home + "-other"), home));

            // A file that is not a secret is replaced by one.
            File.WriteAllText(ArtifactOriginSecret.PathOf(home), "short");
            var replaced = ArtifactOriginSecret.LoadOrCreate(home);
            Assert.AreEqual(ArtifactOriginSecret.Length, replaced.Length);
            CollectionAssert.AreEqual(replaced, ArtifactOriginSecret.LoadOrCreate(home));
        }
        finally
        {
            foreach (var folder in new[] { home, home + "-other" })
            {
                if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            }
        }
    }
}
