using System.Text;
using System.Text.Json.Nodes;
using CodeAlta.Artifacts;

namespace CodeAlta.Tests.Artifacts;

[TestClass]
public sealed class ArtifactReviewTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 16, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void AThread_IsAnsweredByAnAgent_AndResolvedByAPersonOnly()
    {
        var anchor = new ArtifactReviewAnchor { Kind = ArtifactReviewAnchorKinds.Element, Page = "index.html", Selector = "#chart", TextSnippet = "p95 latency" };
        var comments = ArtifactReview.Open(new ArtifactReviewComments(), anchor, "abc123", "Alex", ArtifactReviewAuthorKinds.User, "Use a log scale.", Now);
        var id = comments.Threads.Single().Id!;
        Assert.AreEqual(ArtifactReviewStatuses.Open, comments.Threads[0].Status);

        comments = ArtifactReview.Reply(comments, id, "CodeAlta", ArtifactReviewAuthorKinds.Agent, "Done: the axis is logarithmic.", Now.AddMinutes(1));
        Assert.AreEqual(ArtifactReviewStatuses.Open, comments.Threads[0].Status, "A reply of an agent changes no state.");
        comments = ArtifactReview.Address(comments, id);
        Assert.AreEqual(ArtifactReviewStatuses.Addressed, comments.Threads[0].Status);

        var addressed = comments;
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => ArtifactReview.Resolve(addressed, id, ArtifactReviewAuthorKinds.Agent));
        comments = ArtifactReview.Resolve(comments, id, ArtifactReviewAuthorKinds.User);
        Assert.AreEqual(ArtifactReviewStatuses.Resolved, comments.Threads[0].Status);
        Assert.AreEqual(ArtifactReviewStatuses.Resolved, ArtifactReview.Address(comments, id).Threads[0].Status, "An agent does not reopen what a person resolved.");

        comments = ArtifactReview.Reply(comments, id, "Alex", ArtifactReviewAuthorKinds.User, "The labels overlap now.", Now.AddMinutes(2));
        Assert.AreEqual(ArtifactReviewStatuses.Open, comments.Threads[0].Status, "A person who replies opens the thread again.");
        Assert.HasCount(3, comments.Threads[0].Comments);
        Assert.ThrowsExactly<KeyNotFoundException>(() => ArtifactReview.Address(addressed, "no-such-thread"));
        Assert.ThrowsExactly<ArgumentException>(() => ArtifactReview.Reply(addressed, id, "Someone", "robot", "Hello", Now));
    }

    [TestMethod]
    public void APersonCanEditTheirOwnComment_WhileKeepingMetadataAndRefusingAgentComments()
    {
        var anchor = new ArtifactReviewAnchor { Kind = ArtifactReviewAnchorKinds.Element, Page = "index.html", Selector = "#chart", TextSnippet = "p95 latency" };
        var comments = ArtifactReview.Open(new ArtifactReviewComments(), anchor, "abc123", "Alex", ArtifactReviewAuthorKinds.User, "Use a log scale.", Now);
        var threadId = comments.Threads[0].Id!;
        var userCommentId = comments.Threads[0].Comments[0].Id!;
        comments.Threads[0].Comments[0].Attachments = ["pictures/shot.png"];
        comments = ArtifactReview.Reply(comments, threadId, "CodeAlta", ArtifactReviewAuthorKinds.Agent, "Done.", Now.AddMinutes(1));
        var agentCommentId = comments.Threads[0].Comments[1].Id!;
        comments = ArtifactReview.Address(comments, threadId);

        // Editing with the same text is a clean no-op and does not stamp UpdatedAt.
        var unchanged = ArtifactReview.Edit(comments, threadId, userCommentId, ArtifactReviewAuthorKinds.User, "Use a log scale.", Now.AddMinutes(2));
        Assert.IsNull(unchanged.Threads[0].Comments[0].UpdatedAt);

        // Editing updates Body and UpdatedAt while keeping Id, Author, CreatedAt, Attachments and thread Status intact.
        var editedAt = Now.AddMinutes(3);
        var edited = ArtifactReview.Edit(comments, threadId, userCommentId, ArtifactReviewAuthorKinds.User, "Use a log-10 scale with minor ticks.", editedAt);
        var updated = edited.Threads[0].Comments[0];
        Assert.AreEqual("Use a log-10 scale with minor ticks.", updated.Body);
        Assert.AreEqual(editedAt, updated.UpdatedAt);
        Assert.AreEqual((userCommentId, "Alex", ArtifactReviewAuthorKinds.User, Now), (updated.Id, updated.Author, updated.AuthorKind, updated.CreatedAt));
        CollectionAssert.AreEqual(new[] { "pictures/shot.png" }, updated.Attachments!.ToArray());
        Assert.AreEqual(ArtifactReviewStatuses.Addressed, edited.Threads[0].Status, "Editing a comment leaves the thread state as it was.");

        // Round-trip through JSON preserves UpdatedAt and leaves unedited comments without it.
        var roundTrip = ArtifactReview.Read(ArtifactReview.Write(edited));
        Assert.AreEqual(ArtifactManifestState.Current, roundTrip.State);
        Assert.AreEqual(editedAt, roundTrip.Comments!.Threads[0].Comments[0].UpdatedAt);
        Assert.IsNull(roundTrip.Comments.Threads[0].Comments[1].UpdatedAt);

        // Refusals: agent caller, agent-authored comment, empty text, unknown ids.
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => ArtifactReview.Edit(edited, threadId, userCommentId, ArtifactReviewAuthorKinds.Agent, "Nope.", Now.AddMinutes(4)));
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => ArtifactReview.Edit(edited, threadId, agentCommentId, ArtifactReviewAuthorKinds.User, "Changed agent.", Now.AddMinutes(4)));
        Assert.ThrowsExactly<ArgumentException>(() => ArtifactReview.Edit(edited, threadId, userCommentId, ArtifactReviewAuthorKinds.User, "   ", Now.AddMinutes(4)));
        Assert.ThrowsExactly<KeyNotFoundException>(() => ArtifactReview.Edit(edited, "no-thread", userCommentId, ArtifactReviewAuthorKinds.User, "x", Now.AddMinutes(4)));
        Assert.ThrowsExactly<KeyNotFoundException>(() => ArtifactReview.Edit(edited, threadId, "no-comment", ArtifactReviewAuthorKinds.User, "x", Now.AddMinutes(4)));
    }

    [TestMethod]
    public void APersonCanRemoveACommentOrWholeThread_WhileAgentsAreRefused()
    {
        var anchor = new ArtifactReviewAnchor { Kind = ArtifactReviewAnchorKinds.Element, Page = "index.html", Selector = "#chart", TextSnippet = "p95 latency" };
        var comments = ArtifactReview.Open(new ArtifactReviewComments(), anchor, "abc123", "Alex", ArtifactReviewAuthorKinds.User, "First.", Now);
        var t1 = comments.Threads[0].Id!;
        comments = ArtifactReview.Reply(comments, t1, "CodeAlta", ArtifactReviewAuthorKinds.Agent, "Done.", Now.AddMinutes(1));
        comments = ArtifactReview.Reply(comments, t1, "Alex", ArtifactReviewAuthorKinds.User, "One more tweak.", Now.AddMinutes(2));
        var c1 = comments.Threads[0].Comments[0].Id!;
        var cAgent = comments.Threads[0].Comments[1].Id!;
        var cReply = comments.Threads[0].Comments[2].Id!;
        comments = ArtifactReview.Open(comments, new ArtifactReviewAnchor { Kind = ArtifactReviewAnchorKinds.Document }, "abc123", "Alex", ArtifactReviewAuthorKinds.User, "Solo note.", Now.AddMinutes(3));
        var t2 = comments.Threads[1].Id!;
        var cSolo = comments.Threads[1].Comments[0].Id!;

        // Removing a reply leaves the rest of the thread intact.
        var withoutReply = ArtifactReview.DeleteComment(comments, t1, cReply, ArtifactReviewAuthorKinds.User);
        Assert.HasCount(2, withoutReply.Threads);
        CollectionAssert.AreEqual(new[] { c1, cAgent }, withoutReply.Threads[0].Comments.Select(static c => c.Id).ToArray());

        // Removing the sole comment of a thread removes the thread itself so the review stays valid.
        var withoutSolo = ArtifactReview.DeleteComment(withoutReply, t2, cSolo, ArtifactReviewAuthorKinds.User);
        Assert.HasCount(1, withoutSolo.Threads);
        Assert.AreEqual(t1, withoutSolo.Threads[0].Id);
        Assert.AreEqual(ArtifactManifestState.Current, ArtifactReview.Read(ArtifactReview.Write(withoutSolo)).State);

        // Removing a whole thread (even when an agent has replied) removes it completely.
        var empty = ArtifactReview.DeleteThread(withoutSolo, t1, ArtifactReviewAuthorKinds.User);
        Assert.IsEmpty(empty.Threads);
        Assert.AreEqual(ArtifactManifestState.Current, ArtifactReview.Read(ArtifactReview.Write(empty)).State);

        // Refusals: agents cannot delete, person cannot delete an agent's comment individually, unknown ids throw.
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => ArtifactReview.DeleteComment(comments, t1, cReply, ArtifactReviewAuthorKinds.Agent));
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => ArtifactReview.DeleteComment(comments, t1, cAgent, ArtifactReviewAuthorKinds.User));
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => ArtifactReview.DeleteThread(comments, t1, ArtifactReviewAuthorKinds.Agent));
        Assert.ThrowsExactly<KeyNotFoundException>(() => ArtifactReview.DeleteThread(comments, "no-thread", ArtifactReviewAuthorKinds.User));
        Assert.ThrowsExactly<KeyNotFoundException>(() => ArtifactReview.DeleteComment(comments, t1, "no-comment", ArtifactReviewAuthorKinds.User));
    }

    [TestMethod]
    public void TheComments_AreSavedInTheReviewFolder_AndReadBackWithWhatThisVersionDoesNotKnow()
    {
        var folder = Path.Combine(Path.GetTempPath(), "codealta-artifact-review-" + Guid.NewGuid().ToString("N"), "review");
        try
        {
            Assert.IsEmpty(ArtifactReview.Load(folder).Comments!.Threads, "A review without comments is an empty one.");

            const string content = """
                {
                  "schemaVersion": 1,
                  "threads": [{
                    "id": "t1", "revision": "abc123", "status": "addressed", "priority": "high",
                    "anchor": { "kind": "type", "typeAnchor": { "slide": 3 }, "rect": { "x": 1, "y": 2, "width": 30, "height": 40, "rotation": 15 } },
                    "comments": [{ "id": "c1", "author": "Alex", "authorKind": "user", "createdAt": "2026-11-26T16:00:00+00:00", "body": "Shorter title." }]
                  }]
                }
                """;
            var read = ArtifactReview.Read(Encoding.UTF8.GetBytes(content));
            Assert.AreEqual(ArtifactManifestState.Current, read.State);
            Assert.IsEmpty(read.Problems);

            Assert.IsTrue(ArtifactReview.Save(folder, read.Comments!, expectedRevision: string.Empty), "A review that has no file yet is at the empty revision.");
            Assert.IsFalse(ArtifactReview.Save(folder, read.Comments!, expectedRevision: string.Empty), "The file is there now: a second first save would write over it.");
            var loaded = ArtifactReview.Load(folder);
            Assert.IsTrue(loaded.IsWritable);

            // Two readers of the same review: the one who saves second has not seen what the first saved, and is told so.
            var other = ArtifactReview.Load(folder);
            Assert.IsTrue(ArtifactReview.Save(folder, ArtifactReview.Resolve(loaded.Comments!, "t1", ArtifactReviewAuthorKinds.User), loaded.Revision));
            Assert.IsFalse(ArtifactReview.Save(folder, ArtifactReview.Reply(other.Comments!, "t1", "CodeAlta", ArtifactReviewAuthorKinds.Agent, "Done.", Now), other.Revision));
            Assert.AreEqual(ArtifactReviewStatuses.Resolved, ArtifactReview.Load(folder).Comments!.Threads.Single().Status, "What the first saved is still there.");
            var again = ArtifactReview.Load(folder);
            Assert.IsTrue(ArtifactReview.Save(folder, ArtifactReview.Reply(again.Comments!, "t1", "CodeAlta", ArtifactReviewAuthorKinds.Agent, "Done.", Now), again.Revision));
            loaded = ArtifactReview.Load(folder);

            // A newer CodeAlta wrote the file meanwhile: what this version read before is not written over it.
            File.WriteAllText(Path.Combine(folder, ArtifactReviewComments.FileName), """{ "schemaVersion": 2, "threads": [] }""");
            Assert.IsFalse(ArtifactReview.Save(folder, loaded.Comments!, loaded.Revision));
            File.WriteAllBytes(Path.Combine(folder, ArtifactReviewComments.FileName), ArtifactReview.Write(loaded.Comments!));
            loaded = ArtifactReview.Load(folder);
            Assert.AreEqual("resolved", loaded.Comments!.Threads.Single().Status);
            var root = JsonNode.Parse(File.ReadAllBytes(Path.Combine(folder, ArtifactReviewComments.FileName)))!;
            Assert.AreEqual("high", root["threads"]![0]!["priority"]!.GetValue<string>(), "A member this version does not know is written back.");
            Assert.AreEqual(3, root["threads"]![0]!["anchor"]!["typeAnchor"]!["slide"]!.GetValue<int>(), "What the type says of the place is kept as it is.");
            Assert.AreEqual(15, root["threads"]![0]!["anchor"]!["rect"]!["rotation"]!.GetValue<int>(), "And so is what a later version says of an area.");
            Assert.AreEqual(30, root["threads"]![0]!["anchor"]!["rect"]!["width"]!.GetValue<double>());
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(folder)!, recursive: true);
        }
    }

    [TestMethod]
    public void TheComments_AreAFileOfTheArtifact_NeverALinkToAnotherOne()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-artifact-review-link-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            // The review of another artifact, which a link in this one names.
            var other = Directory.CreateDirectory(Path.Combine(root, "other", "review")).FullName;
            var comments = ArtifactReview.Open(new ArtifactReviewComments(), new ArtifactReviewAnchor(), null, "user", ArtifactReviewAuthorKinds.User, "Elsewhere.", DateTimeOffset.UnixEpoch);
            Assert.IsTrue(ArtifactReview.Save(other, comments, string.Empty));
            var review = Directory.CreateDirectory(Path.Combine(root, "report", "review")).FullName;
            try
            {
                File.CreateSymbolicLink(Path.Combine(review, ArtifactReviewComments.FileName), Path.Combine(other, ArtifactReviewComments.FileName));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Assert.Inconclusive("This system does not let the test create a link.");
            }

            var read = ArtifactReview.Load(review);

            Assert.AreEqual((ArtifactManifestState.Invalid, "review.link"), (read.State, read.Problems.Single().Code));
            Assert.IsNull(read.Comments);
            Assert.ThrowsExactly<InvalidDataException>(() => ArtifactReview.Save(review, comments, string.Empty));
            Assert.AreEqual(1, ArtifactReview.Load(other).Comments!.Threads.Count, "The other review is as it was.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void CommentsThatAreNotValid_AreRefusedWithEveryReason_AndNewerOnesAreNotWritten()
    {
        var invalid = ArtifactReview.Read("""
            {
              "schemaVersion": 1,
              "threads": [
                { "id": "t1", "status": "done", "anchor": { "kind": "document" }, "comments": [{ "id": "c1", "authorKind": "user", "body": "Fine." }] },
                { "id": "t1", "status": "open", "anchor": { "kind": "document" }, "comments": [{ "id": "c1", "authorKind": "user", "body": "Again." }] },
                { "id": "t2", "status": "open", "anchor": { "kind": "element", "page": "../other.html" }, "comments": [] }
              ]
            }
            """u8);
        Assert.AreEqual(ArtifactManifestState.Invalid, invalid.State);
        CollectionAssert.AreEquivalent(
            new[] { "review.thread.status", "review.thread.id", "review.thread.anchor", "review.thread.comments" },
            invalid.Problems.Select(static problem => problem.Code).ToArray());

        var newer = ArtifactReview.Read("""{ "schemaVersion": 2, "threads": [{ "id": "t1", "status": "snoozed" }] }"""u8);
        Assert.AreEqual(ArtifactManifestState.Newer, newer.State);
        Assert.IsFalse(newer.IsWritable);
        Assert.ThrowsExactly<ArgumentException>(() => ArtifactReview.Write(newer.Comments!));
        Assert.AreEqual("review.schemaVersion", ArtifactReview.Read("{}"u8).Problems.Single().Code);
        // A list written as null, and a file attached from outside the review folder.
        Assert.AreEqual("review.threads", ArtifactReview.Read("""{ "schemaVersion": 1, "threads": null }"""u8).Problems.Single().Code);
        Assert.AreEqual("review.thread.comments", ArtifactReview.Read("""{ "schemaVersion": 1, "threads": [{ "id": "t1", "status": "open", "anchor": { "kind": "document" }, "comments": null }] }"""u8).Problems.Single().Code);
        Assert.AreEqual("review.thread.attachments", ArtifactReview.Read("""{ "schemaVersion": 1, "threads": [{ "id": "t1", "status": "open", "anchor": { "kind": "document" }, "comments": [{ "id": "c1", "authorKind": "user", "body": "x", "attachments": ["shot.png", "../../../etc/passwd"] }] }] }"""u8).Problems.Single().Code);
        Assert.AreEqual("review.thread.comments", ArtifactReview.Read("""{ "schemaVersion": 1, "threads": [{ "id": "t1", "status": "open", "anchor": { "kind": "document" }, "comments": [{ "id": "c1", "authorKind": "user", "body": "x" }, { "id": "c1", "authorKind": "agent", "body": "y" }] }] }"""u8).Problems.Single().Code);
        Assert.ThrowsExactly<ArgumentException>(() => ArtifactReview.Open(new ArtifactReviewComments(), new ArtifactReviewAnchor { Kind = "somewhere" }, null, "Alex", ArtifactReviewAuthorKinds.User, "x", Now));
        Assert.ThrowsExactly<ArgumentException>(() => ArtifactReview.Open(new ArtifactReviewComments(), new ArtifactReviewAnchor { Kind = ArtifactReviewAnchorKinds.Element, Page = "../x.html" }, null, "Alex", ArtifactReviewAuthorKinds.User, "x", Now));
        Assert.AreEqual("review.json", ArtifactReview.Read("nope"u8).Problems.Single().Code);
    }
}
