using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Compaction;
using static CodeAlta.Tests.AgentAudioMediaTypesTests;

namespace CodeAlta.Tests;

[TestClass]
public sealed class AgentAudioInputsTests
{
    private static AgentProviderProfile Transport => new() { SupportsAudioInput = true };
    private static AgentModelInfo Model => new("reader", Capabilities: new Dictionary<string, object?> { ["inputModalities"] = new[] { "text", "audio" } });

    [TestMethod]
    public void BothModelAndTransportMustAgreeAndExplicitDenialsOverrideEnrichment()
    {
        Assert.IsTrue(AgentAudioInputs.AcceptsAudio(Model, Transport));
        Assert.IsFalse(AgentAudioInputs.AcceptsAudio(Model, new AgentProviderProfile()));
        Assert.IsFalse(AgentAudioInputs.AcceptsAudio(Model, null));
        Assert.IsFalse(AgentAudioInputs.AcceptsAudio(null, Transport));
        Assert.IsNull(AgentAudioInputCapability.Read(new AgentModelInfo("reader")));
        var metadata = new Dictionary<string, object?> { ["input_modalities"] = new object?[] { null, "Audio" } };
        var model = new AgentModelInfo("reader", Capabilities: metadata);
        Assert.IsTrue(AgentAudioInputs.AcceptsAudio(model, Transport));
        metadata["input_modalities"] = JsonSerializer.SerializeToElement(new[] { "text", "audio" });
        Assert.IsTrue(AgentAudioInputs.AcceptsAudio(model, Transport));
        foreach (var key in new[] { "supportsAudioInput", "audioInput", "supportsAudio" })
        {
            metadata[key] = JsonSerializer.SerializeToElement(false);
            Assert.IsFalse(AgentAudioInputs.AcceptsAudio(model, Transport));
            metadata[key] = true;
            Assert.IsTrue(AgentAudioInputs.AcceptsAudio(model, Transport));
        }
        metadata["supportsAudioInput"] = false;
        Assert.IsFalse(AgentAudioInputs.AcceptsAudio(model, Transport));
    }

    [TestMethod]
    public void AttachedAndReferencedAudioStayReferencesUntilTheRequest()
    {
        using var temp = TestTempDirectory.Create();
        var path = Path.Combine(temp.Path, "voice.wav");
        var reference = AgentAttachedFiles.Map(new AgentInputItem.LocalFile(path, "voice.wav", "audio/x-wav"));
        Assert.AreEqual(new AgentMessagePart.Uri(path, "audio/wav", "voice.wav"), reference);
        Assert.IsTrue(AgentAudioInputs.IsAudio(new AgentInputItem.File(path)));
        Assert.IsFalse(AgentAudioInputs.IsAudio(new AgentInputItem.File(path, LineRange: new AgentLineRange(1, 2))));
        var messages = new[] { User(reference) };
        var unsupported = AgentAudioInputs.Resolve(messages, Model, null, null, false);
        Assert.AreEqual(new AgentMessagePart.Text($"File: {path} (this model does not accept audio input)"), unsupported[0].Parts[0]);
        var confidential = AgentAudioInputs.Resolve(messages, Model, Transport, null, true);
        Assert.AreEqual(new AgentMessagePart.Text("File: voice.wav (audio omitted in confidential mode)"), confidential[0].Parts[0]);
        Assert.IsInstanceOfType<AgentMessagePart.Uri>(messages[0].Parts[0]);
        StringAssert.Contains(Assert.IsInstanceOfType<AgentMessagePart.Text>(Resolve()).Value, "no longer exists");

        var bytes = Wav(8_000);
        File.WriteAllBytes(path, bytes);
        var cache = new AgentAudioInputCache();
        var first = Assert.IsInstanceOfType<AgentMessagePart.Data>(Resolve(cache));
        Assert.AreEqual(Convert.ToBase64String(bytes), first.Base64Data);
        Assert.AreSame(first, Resolve(cache));
        bytes[^1]++;
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
        var changed = Assert.IsInstanceOfType<AgentMessagePart.Data>(Resolve(cache));
        Assert.AreEqual(Convert.ToBase64String(bytes), changed.Base64Data);
        cache.Clear();
        Assert.AreNotSame(changed, Resolve(cache));
        File.WriteAllBytes(path, "not audio"u8.ToArray());
        StringAssert.Contains(Assert.IsInstanceOfType<AgentMessagePart.Text>(Resolve(cache)).Value, "invalid");

        AgentMessagePart Resolve(AgentAudioInputCache? reads = null) => AgentAudioInputs.Resolve(messages, Model, Transport, reads, false)[0].Parts[0];
    }

    [TestMethod]
    public void EnforcesEncodedSizeIncludingPrefixAndDurationAtNativeRate()
    {
        using var temp = TestTempDirectory.Create();
        var path = Path.Combine(temp.Path, "clip.wav");
        var messages = new[] { User(new AgentMessagePart.Uri(path, "audio/wav")) };
        // Raw bytes whose base64 alone would fit but whose data URL would not.
        using (var stream = File.Create(path)) stream.SetLength(50L * 1024 * 1024 / 4 * 3);
        StringAssert.Contains(Assert.IsInstanceOfType<AgentMessagePart.Text>(Resolve()).Value, "50 MiB");
        File.WriteAllBytes(path, Wav(1_200 * 100 + 1, rate: 100));
        StringAssert.Contains(Assert.IsInstanceOfType<AgentMessagePart.Text>(Resolve()).Value, "20 minute");
        File.WriteAllBytes(path, Wav(1_200 * 100, rate: 100));
        Assert.IsInstanceOfType<AgentMessagePart.Data>(Resolve());

        AgentMessagePart Resolve() => AgentAudioInputs.Resolve(messages, Model, Transport, null, false)[0].Parts[0];
    }

    [TestMethod]
    public void BudgetReservesUnknownDurationsAndKeepsNewestAcrossAndWithinTurns()
    {
        using var temp = TestTempDirectory.Create();
        var path = Path.Combine(temp.Path, "clip.mp3");
        File.WriteAllBytes(path, [0xff, 0xfb, 0x90, 0]);
        var older = new AgentMessagePart.Uri(path, "audio/mp3", "older.mp3");
        var newest = older with { Name = "newest.mp3" };
        var known = new AgentMessagePart.Data(Convert.ToBase64String(Wav(198 * 100, rate: 100)), "audio/wave", "short.wav");
        var cache = new AgentAudioInputCache();
        var messages = new[] { User(older), User(older, known, newest) };
        for (var pass = 0; pass < 2; pass++)
        {
            var resolved = AgentAudioInputs.Resolve(messages, Model, Transport, cache, false);
            foreach (var message in resolved)
                StringAssert.Contains(Assert.IsInstanceOfType<AgentMessagePart.Text>(message.Parts[0]).Value, "64 MiB");
            Assert.AreEqual("audio/wav", Assert.IsInstanceOfType<AgentMessagePart.Data>(resolved[1].Parts[1]).MediaType);
            Assert.AreEqual("newest.mp3", Assert.IsInstanceOfType<AgentMessagePart.Data>(resolved[1].Parts[2]).Name);
        }
    }

    [TestMethod]
    public void AgentMediaCompactionPrunesReferencesAndInlineAudioUnlessPreserved()
    {
        var message = User(new AgentMessagePart.Uri("/private/clip", "audio/mpeg", "clip.mp3"), new AgentMessagePart.Data("AAAA", "audio/ogg"));
        Assert.IsTrue(AgentMediaCompaction.ContainsPrunableInlineImages([message]));
        Assert.IsFalse(AgentMediaCompaction.ContainsPrunableInlineImages([message], _ => true));
        Assert.AreSame(message, AgentMediaCompaction.PruneInlineImages([message], _ => true).Messages[0]);
        var result = AgentMediaCompaction.PruneInlineImages([message]);
        Assert.AreEqual(2, result.PrunedAudioCount);
        Assert.AreEqual(4L, result.PrunedBase64Characters);
        Assert.IsFalse(AgentMediaCompaction.ContainsPrunableInlineImages(result.Messages));
        foreach (var part in result.Messages[0].Parts)
        {
            var note = Assert.IsInstanceOfType<AgentMessagePart.Text>(part);
            StringAssert.Contains(note.Value, "Audio attachment omitted from retained context");
            Assert.IsFalse(note.Value.Contains("/private", StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public void AgentTokenEstimatorCountsSecondsForInlineAndReferencedWavAndBoundsUnknownAudio()
    {
        using var temp = TestTempDirectory.Create();
        var path = Path.Combine(temp.Path, "clip.wav");
        var wav = Wav(8_001);
        File.WriteAllBytes(path, wav);
        Assert.AreEqual(11L, Tokens(new AgentMessagePart.Uri(path, "audio/vnd.wave")));
        Assert.AreEqual(11L, Tokens(new AgentMessagePart.Data(Convert.ToBase64String(wav), "audio/wav")));
        Assert.AreEqual(12_000L, Tokens(new AgentMessagePart.Data("AAAA", "audio/ogg")));
        Assert.AreEqual(12_000L, Tokens(new AgentMessagePart.Uri(path, "audio/x-m4a")));
        Assert.AreEqual(12_000L, Tokens(new AgentMessagePart.Uri(path + ".missing", "audio/wav")));
        Assert.AreEqual(12_000L, Tokens(new AgentMessagePart.Data(Convert.ToBase64String(Wav(1_201, rate: 1)), "audio/wav")));

        static long Tokens(AgentMessagePart part) => AgentTokenEstimator.EstimateMessage(User(part)) - AgentTokenEstimator.EstimateMessage(User());
    }

    private static AgentConversationMessage User(params AgentMessagePart[] parts) => new(AgentConversationRole.User, parts);
}
