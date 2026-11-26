using CodeAlta.Artifacts;

namespace CodeAlta.Tests.Artifacts;

[TestClass]
public sealed class ArtifactOriginTests
{
    private static readonly byte[] Secret = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];

    [TestMethod]
    public void EachCopyOfAnArtifact_HasItsOwnOrigin_WhichNothingInTheArtifactChooses()
    {
        var root = Path.Combine(Path.GetTempPath(), "codealta-artifact-origin-" + Guid.NewGuid().ToString("N"));
        try
        {
            var first = Directory.CreateDirectory(Path.Combine(root, "project", "designs", "deck")).FullName;
            var second = Directory.CreateDirectory(Path.Combine(root, "project", ".alta", "artifacts", "deck")).FullName;
            // The two copies hold the same manifest, with the same identity.
            foreach (var folder in new[] { first, second }) File.WriteAllText(Path.Combine(folder, "artifact.json"), """{ "schemaVersion": 1, "id": "019a2f7c-3e18-7b20-9a14-8d2f41c0e112" }""");

            var origin = ArtifactOrigin.Compute(Secret, first);

            Assert.AreEqual(ArtifactOrigin.Length, origin.Length);
            Assert.IsTrue(origin.All(static character => character is (>= '0' and <= '9') or (>= 'a' and <= 'f')), origin);
            Assert.AreNotEqual(origin, ArtifactOrigin.Compute(Secret, second), "Two copies never share the storage of a page.");
            Assert.AreEqual(origin, ArtifactOrigin.Compute(Secret, first + Path.DirectorySeparatorChar), "The same folder is the same origin, however its path is written.");
            Assert.AreEqual(origin, ArtifactOrigin.Compute(Secret, Path.Combine(first, "..", "deck")));
            Assert.AreNotEqual(origin, ArtifactOrigin.Compute([.. Secret, 17], first), "Another profile gives another origin: an origin is not guessed from a path.");
            if (TestLinks.CanCreateSymbolicLinks)
            {
                var link = Path.Combine(root, "link-to-deck");
                Directory.CreateSymbolicLink(link, first);
                Assert.AreEqual(origin, ArtifactOrigin.Compute(Secret, link), "A link to the folder is the folder.");
            }

            // A folder has one spelling on the disk: asked by another one, where the volume takes it, it is the same copy.
            var shouted = Path.Combine(Path.GetDirectoryName(first)!, "DECK");
            if (Directory.Exists(shouted)) Assert.AreEqual(origin, ArtifactOrigin.Compute(Secret, shouted));
            else
            {
                Directory.CreateDirectory(shouted);
                Assert.AreNotEqual(origin, ArtifactOrigin.Compute(Secret, shouted), "Two folders a volume keeps apart are two copies.");
            }

            Assert.ThrowsExactly<ArgumentException>(() => ArtifactOrigin.Compute([1, 2, 3], first));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
