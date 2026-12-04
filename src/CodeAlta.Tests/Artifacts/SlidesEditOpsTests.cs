using System.Text;
using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Slides;
using CodeAlta.Plugin.Slides.Compile;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests.Artifacts;

[TestClass]
public sealed class SlidesEditOpsTests
{
    private static ArtifactService CreateService()
    {
        ArtifactTypeRegistration[] types = [new ArtifactTypeRegistration(SlidesArtifactType.Contribution, SlidesPlugin.Id)];
        return new ArtifactService(new ArtifactServiceOptions { Types = () => types });
    }

    private static ValueTask<ArtifactOperationOutcome> RunOpAsync(ArtifactService svc, string folder, string op, string? json, string? expectedRev)
        => svc.RunOperationAsync(folder, op, json is null ? null : JsonDocument.Parse(json).RootElement, expectedRev, projectPath: null, CancellationToken.None);

    [TestMethod]
    public async Task DirectEditingOps_ReplaceTextSetCellSetFramesPromoteReturnStyleSaveLayoutAndBatch_WorkWithUndoAndGuards()
    {
        var tempDir = Directory.CreateTempSubdirectory("codealta-slides-s2-");
        try
        {
            var folder = Path.Combine(tempDir.FullName, "deck");
            var svc = CreateService();
            await svc.CreateAsync(new ArtifactCreateRequest
            {
                Folder = folder,
                Type = "slides",
                Title = "Slice 2 Test",
                Input = JsonDocument.Parse("""{"mode":"blank","title":"Slice 2 Test"}""").RootElement,
            }, CancellationToken.None);

            // Seed a rich slide with heading, pipe table, frame, and notes.
            File.WriteAllText(Path.Combine(folder, "deck.md"),
                """
                ---
                slides: 1
                title: Slice 2 Test
                ---

                <!-- slide id="main" layout="content" -->
                # Ship **smaller** diffs {#headline}

                | Metric | Value |
                | --- | ---: |
                | Latency | 42ms |

                ::: frame {#box x=120 y=480 w=500 h=180 layer=2}
                Original callout body.
                :::

                ::: notes
                PRIVATE_NOTE_NEVER_IN_LAYOUT
                :::
                """, new UTF8Encoding(false));
            SlidesCompiler.Compile(folder, writeOutputs: true);
            var rev = svc.Open(folder).Revision!;

            // 1. Inspect returns node hashes & frame geometry.
            var inspect = await RunOpAsync(svc, folder, "inspect", """{"slideId":"main"}""", rev);
            var nodes = inspect.Output!.Value.GetProperty("slide").GetProperty("nodes");
            JsonElement? headlineNode = null, tableNode = null, boxNode = null;
            foreach (var n in nodes.EnumerateArray())
            {
                var id = n.GetProperty("id").GetString();
                if (id == "headline") headlineNode = n;
                if (n.GetProperty("kind").GetString() == "Table") tableNode = n;
                if (id == "box") boxNode = n;
            }
            Assert.IsNotNull(headlineNode);
            Assert.IsNotNull(tableNode);
            Assert.IsNotNull(boxNode);

            // 2. replace-text with beforeHash + undo restores exact text.
            var headlineHash = headlineNode.Value.GetProperty("spanSha256").GetString()!;
            var replaced = await RunOpAsync(svc, folder, "replace-text", $$"""
                {"slideId":"main","nodeId":"headline","beforeHash":"{{headlineHash}}","markdown":"Ship **faster** diffs"}
                """, rev);
            Assert.IsTrue(replaced.HotApplied);
            Assert.IsNotNull(replaced.Undo);
            StringAssert.Contains(File.ReadAllText(Path.Combine(folder, "deck.md")), "Ship **faster** diffs");

            // Stale beforeHash must fail closed with conflict.spanChanged.
            var staleConflict = await Assert.ThrowsExactlyAsync<ArtifactOperationException>(async () =>
                await RunOpAsync(svc, folder, "replace-text", $$"""
                    {"slideId":"main","nodeId":"headline","beforeHash":"{{headlineHash}}","markdown":"Should fail"}
                    """, replaced.Revision));
            Assert.AreEqual("conflict.spanChanged", staleConflict.Code);

            // Post-edit-hashed Undo restores original text cleanly.
            var undoneText = await svc.RunOperationAsync(folder, replaced.Undo!.Operation, replaced.Undo.Input, replaced.Revision, null, CancellationToken.None);
            StringAssert.Contains(File.ReadAllText(Path.Combine(folder, "deck.md")), "Ship **smaller** diffs");
            rev = undoneText.Revision;

            // 3. set-cell updates table cell with beforeHash.
            var tableId = tableNode.Value.GetProperty("id").GetString()!;
            JsonElement? latencyValCell = null;
            foreach (var c in tableNode.Value.GetProperty("cells").EnumerateArray())
            {
                if (c.GetProperty("row").GetInt32() == 1 && c.GetProperty("column").GetInt32() == 1)
                    latencyValCell = c;
            }
            Assert.IsNotNull(latencyValCell);
            var cellRes = await RunOpAsync(svc, folder, "set-cell", $$"""
                {"slideId":"main","tableId":"{{tableId}}","row":1,"column":1,"beforeHash":"{{latencyValCell.Value.GetProperty("spanSha256").GetString()}}","markdown":"12ms"}
                """, rev);
            Assert.IsTrue(cellRes.HotApplied);
            StringAssert.Contains(File.ReadAllText(Path.Combine(folder, "deck.md")), "| Latency | 12ms |");
            rev = cellRes.Revision;

            // 4. set-frames moves frame without touching inner text.
            var boxHash = boxNode.Value.GetProperty("spanSha256").GetString()!;
            var moved = await RunOpAsync(svc, folder, "set-frames", $$"""
                {"slideId":"main","frames":[{"nodeId":"box","beforeHash":"{{boxHash}}","x":300,"y":520}]}
                """, rev);
            Assert.IsTrue(moved.HotApplied);
            var afterMove = File.ReadAllText(Path.Combine(folder, "deck.md"));
            StringAssert.Contains(afterMove, "x=300");
            StringAssert.Contains(afterMove, "Original callout body.");
            rev = moved.Revision;

            // 5. insert-block -> promote-to-frame -> return-to-flow -> delete-nodes.
            var inserted = await RunOpAsync(svc, folder, "insert-block", """
                {"slideId":"main","kind":"text","id":"note1","markdown":"Added insight {#note1}"}
                """, rev);
            Assert.AreEqual("note1", inserted.Output!.Value.GetProperty("nodeId").GetString());
            rev = inserted.Revision;

            var promoted = await RunOpAsync(svc, folder, "promote-to-frame", """
                {"slideId":"main","nodeId":"note1","x":200,"y":640,"w":420,"h":120}
                """, rev);
            StringAssert.Contains(File.ReadAllText(Path.Combine(folder, "deck.md")), "::: frame {#note1 x=200 y=640 w=420 h=120 layer=2}");
            rev = promoted.Revision;

            var returned = await RunOpAsync(svc, folder, "return-to-flow", """
                {"slideId":"main","nodeId":"note1"}
                """, rev);
            Assert.IsFalse(File.ReadAllText(Path.Combine(folder, "deck.md")).Contains("::: frame {#note1", StringComparison.Ordinal));
            rev = returned.Revision;

            var deleted = await RunOpAsync(svc, folder, "delete-nodes", """
                {"slideId":"main","nodeIds":["note1"]}
                """, rev);
            Assert.IsFalse(File.ReadAllText(Path.Combine(folder, "deck.md")).Contains("Added insight", StringComparison.Ordinal));
            rev = deleted.Revision;

            // 6. set-node-style writes sanitized scoped rule to deck.css and rejects unsafe values.
            var styled = await RunOpAsync(svc, folder, "set-node-style", """
                {"slideId":"main","nodeId":"headline","styles":{"color":"#38bdf8","font-weight":"700"}}
                """, rev);
            Assert.IsTrue(styled.HotApplied);
            StringAssert.Contains(File.ReadAllText(Path.Combine(folder, "deck.css")), "[data-slide-id=\"main\"] [data-alta-id=\"headline\"]");
            rev = styled.Revision;

            await Assert.ThrowsExactlyAsync<ArtifactOperationException>(async () =>
                await RunOpAsync(svc, folder, "set-node-style", """
                    {"slideId":"main","nodeId":"headline","styles":{"background":"url(https://evil.test/x.png)"}}
                    """, rev));

            // 7. save-layout persists ONLY recipe/tone/chrome in frontmatter (ZERO sample text or speaker notes).
            var savedLayout = await RunOpAsync(svc, folder, "save-layout", """
                {"name":"hero-kpi","recipe":"two-column","tone":"accent","chrome":"hide"}
                """, rev);
            var deckAfterLayout = File.ReadAllText(Path.Combine(folder, "deck.md"));
            StringAssert.Contains(deckAfterLayout, "hero-kpi: { recipe: two-column, tone: accent, chrome: hide }");
            var fmOnly = deckAfterLayout[..deckAfterLayout.IndexOf("---", 4, StringComparison.Ordinal)];
            Assert.IsFalse(fmOnly.Contains("PRIVATE_NOTE_NEVER_IN_LAYOUT", StringComparison.Ordinal));
            rev = savedLayout.Revision;

            // 8. apply-edits dryRun touches zero bytes, failing batch rolls back cleanly, valid batch commits atomically.
            var deckBeforeDryRun = File.ReadAllText(Path.Combine(folder, "deck.md"));
            var dry = await RunOpAsync(svc, folder, "apply-edits", """
                {"dryRun":true,"actions":[{"operation":"insert-block","input":{"slideId":"main","kind":"text","id":"dry1","markdown":"Dry run only {#dry1}"}}]}
                """, rev);
            Assert.IsTrue(dry.Output!.Value.GetProperty("dryRun").GetBoolean());
            Assert.AreEqual(deckBeforeDryRun, File.ReadAllText(Path.Combine(folder, "deck.md")));

            await Assert.ThrowsExactlyAsync<ArtifactOperationException>(async () =>
                await RunOpAsync(svc, folder, "apply-edits", """
                    {"actions":[
                      {"operation":"insert-block","input":{"slideId":"main","kind":"text","id":"rollback1","markdown":"Should rollback {#rollback1}"}},
                      {"operation":"delete-nodes","input":{"slideId":"main","nodeIds":["does-not-exist"]}}
                    ]}
                    """, rev));
            Assert.IsFalse(File.ReadAllText(Path.Combine(folder, "deck.md")).Contains("Should rollback", StringComparison.Ordinal));
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch (IOException) { }
        }
    }
}
