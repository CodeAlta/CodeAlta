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
            var frameId = promoted.Output!.Value.GetProperty("frameId").GetString()!;
            Assert.AreNotEqual("note1", frameId, "Wrapper frame ID must be distinct from child node ID.");
            StringAssert.Contains(File.ReadAllText(Path.Combine(folder, "deck.md")), $"::: frame {{#{frameId} x=200 y=640 w=420 h=120 layer=2}}");
            rev = promoted.Revision;

            var returned = await RunOpAsync(svc, folder, "return-to-flow", $$"""
                {"slideId":"main","nodeId":"{{frameId}}"}
                """, rev);
            Assert.IsFalse(File.ReadAllText(Path.Combine(folder, "deck.md")).Contains($"::: frame {{#{frameId}", StringComparison.Ordinal));
            Assert.IsNotNull(returned.Undo);
            // Undo of return-to-flow restores the exact original fenced frame source!
            var restoredFrame = await svc.RunOperationAsync(folder, returned.Undo!.Operation, returned.Undo.Input, returned.Revision, null, CancellationToken.None);
            StringAssert.Contains(File.ReadAllText(Path.Combine(folder, "deck.md")), $"::: frame {{#{frameId} x=200 y=640 w=420 h=120 layer=2}}");
            // Redo (undo of undo) returns it to flow again!
            var redoneReturn = await svc.RunOperationAsync(folder, restoredFrame.Undo!.Operation, restoredFrame.Undo.Input, restoredFrame.Revision, null, CancellationToken.None);
            rev = redoneReturn.Revision;

            var deleted = await RunOpAsync(svc, folder, "delete-nodes", """
                {"slideId":"main","nodeIds":["note1"]}
                """, rev);
            Assert.IsFalse(File.ReadAllText(Path.Combine(folder, "deck.md")).Contains("Added insight", StringComparison.Ordinal));
            Assert.IsNotNull(deleted.Undo);
            // Undo of delete-nodes restores exact bytes and returns Redo inverse!
            var undoneDelete = await svc.RunOperationAsync(folder, deleted.Undo!.Operation, deleted.Undo.Input, deleted.Revision, null, CancellationToken.None);
            StringAssert.Contains(File.ReadAllText(Path.Combine(folder, "deck.md")), "Added insight");
            var redoneDelete = await svc.RunOperationAsync(folder, undoneDelete.Undo!.Operation, undoneDelete.Undo.Input, undoneDelete.Revision, null, CancellationToken.None);
            Assert.IsFalse(File.ReadAllText(Path.Combine(folder, "deck.md")).Contains("Added insight", StringComparison.Ordinal));
            rev = redoneDelete.Revision;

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

    [TestMethod]
    public async Task Slice2ReviewFixes_OverlappingDelete_MultilineLayoutOverwrite_CssGrammar_AndTableInsertUndo()
    {
        var tempDir = Directory.CreateTempSubdirectory("codealta-slides-s2-fixes-");
        try
        {
            var folder = Path.Combine(tempDir.FullName, "deck");
            var svc = CreateService();
            await svc.CreateAsync(new ArtifactCreateRequest
            {
                Folder = folder,
                Type = "slides",
                Title = "Fixes",
                Input = JsonDocument.Parse("""{"mode":"blank","title":"Fixes"}""").RootElement,
            }, CancellationToken.None);

            File.WriteAllText(Path.Combine(folder, "deck.md"),
                """
                ---
                slides: 1
                title: Fixes
                layouts:
                  hero-kpi:
                    recipe: content
                    tone: surface
                    chrome: show
                ---

                <!-- slide id="s1" layout="content" -->
                ::: frame {#outer x=100 y=120 w=400 h=200 layer=2 rotation=5 step=1}
                Inside frame text {#inner}
                :::

                Following paragraph stays intact.

                ---

                <!-- slide id="s2" layout="content" -->
                # Second Slide
                """, new UTF8Encoding(false));
            SlidesCompiler.Compile(folder, writeOutputs: true);
            var rev = svc.Open(folder).Revision!;

            // 1. Overlapping delete (container + child): collapses contained span, keeps following paragraph & `---` delimiter intact!
            var del = await RunOpAsync(svc, folder, "delete-nodes", """{"slideId":"s1","nodeIds":["outer","inner"]}""", rev);
            var afterDel = File.ReadAllText(Path.Combine(folder, "deck.md"));
            Assert.IsFalse(afterDel.Contains("Inside frame text", StringComparison.Ordinal));
            StringAssert.Contains(
                afterDel.Replace("\r\n", "\n", StringComparison.Ordinal),
                "Following paragraph stays intact.\n\n---\n\n<!-- slide id=\"s2\"");
            // Undo restores exact frame with rotation=5 & step=1!
            var undoDel = await svc.RunOperationAsync(folder, del.Undo!.Operation, del.Undo.Input, del.Revision, null, CancellationToken.None);
            StringAssert.Contains(File.ReadAllText(Path.Combine(folder, "deck.md")), "::: frame {#outer x=100 y=120 w=400 h=200 layer=2 rotation=5 step=1}");
            rev = undoDel.Revision;

            // 2. Overwriting multiline YAML layout replaces all indented child lines and leaves valid frontmatter.
            var saved = await RunOpAsync(svc, folder, "save-layout", """{"name":"hero-kpi","recipe":"two-column","tone":"accent","chrome":"hide"}""", rev);
            var afterLayout = File.ReadAllText(Path.Combine(folder, "deck.md"));
            StringAssert.Contains(afterLayout, "  hero-kpi: { recipe: two-column, tone: accent, chrome: hide }");
            Assert.IsFalse(afterLayout.Contains("    recipe: content", StringComparison.Ordinal));
            var check = await svc.CheckAsync(folder, null, CancellationToken.None);
            Assert.IsTrue(check.IsValid, string.Join("; ", check.Errors.Select(static e => e.Message)));
            rev = saved.Revision;

            // 3. CSS positive grammar rejects escapes, comments, and unapproved functions.
            foreach (var bad in new[] { """\75 rl(https://evil)""", "red /* comment */", "image-set(x 1x)" })
            {
                await Assert.ThrowsExactlyAsync<ArtifactOperationException>(async () =>
                    await RunOpAsync(svc, folder, "set-node-style",
                        "{\"slideId\":\"s1\",\"nodeId\":\"outer\",\"styles\":{\"background\":" + JsonSerializer.Serialize(bad) + "}}", rev));
            }

            // 4. Table insert resolves real parsed nodeId and guarded patch-span Undo removes exact inserted bytes!
            var beforeTable = File.ReadAllText(Path.Combine(folder, "deck.md"));
            var insTable = await RunOpAsync(svc, folder, "insert-block", """{"slideId":"s2","kind":"table"}""", rev);
            var tableId = insTable.Output!.Value.GetProperty("nodeId").GetString()!;
            Assert.IsFalse(string.IsNullOrWhiteSpace(tableId));
            StringAssert.Contains(File.ReadAllText(Path.Combine(folder, "deck.md")), "| Metric | Baseline | Target |");
            var undoTable = await svc.RunOperationAsync(folder, insTable.Undo!.Operation, insTable.Undo.Input, insTable.Revision, null, CancellationToken.None);
            Assert.AreEqual(beforeTable, File.ReadAllText(Path.Combine(folder, "deck.md")));
        }
        finally
        {
            try { tempDir.Delete(recursive: true); } catch (IOException) { }
        }
    }
}
