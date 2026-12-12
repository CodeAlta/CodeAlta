using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.CodexAppServer.Protocol;
using CodeAlta.Plugin.CodexCli;

namespace CodeAlta.Tests;

[TestClass]
public sealed class CodexCliToolCallsTests
{
    [TestMethod]
    [DataRow("89504E470D0A1A0A", "image.jpg", "image/png")]
    [DataRow("FFD8FF", "image.png", "image/jpeg")]
    [DataRow("474946383961", "image.png", "image/gif")]
    [DataRow("524946460000000057454250", "image.png", "image/webp")]
    [DataRow("010203", "image.JPEG", "image/jpeg")]
    public void GeneratedImage_PrefersTheSignatureToTheExtension(string hex, string name, string mediaType)
    {
        using var temp = TestTempDirectory.Create();
        var path = Path.Combine(temp.Path, name);
        File.WriteAllBytes(path, Convert.FromHexString(hex));

        var result = CodexCliToolCalls.Result(new ThreadItem.ImageGenerationThreadItem { Status = "completed", SavedPath = path });

        Assert.AreEqual(mediaType, result!.Items.OfType<AgentToolResultItem.Image>().Single().MediaType);
    }

    [TestMethod]
    public void ImageGeneration_KeepsThePathsAsTheSourceComputerSawThem()
    {
        var item = new ThreadItem.ImageGenerationThreadItem
        {
            TransparentBackground = true,
            InputImages = [new() { Path = "../images/logo.png" }, new() { Path = @"D:\Art\logo.png" }],
        };
        var tools = new Dictionary<string, AgentToolDefinition>();
        var arguments = CodexCliToolCalls.Map(item, tools, Environment.CurrentDirectory)!.Arguments;

        Assert.IsTrue(arguments.GetProperty("transparent_background").GetBoolean());
        var images = arguments.GetProperty("input_images");
        Assert.AreEqual("../images/logo.png", images[0].GetString());
        Assert.AreEqual(@"D:\Art\logo.png", images[1].GetString());

        item.TransparentBackground = false;
        item.InputImages = [];
        arguments = CodexCliToolCalls.Map(item, tools, Environment.CurrentDirectory)!.Arguments;
        Assert.IsFalse(arguments.TryGetProperty("transparent_background", out _));
        Assert.IsFalse(arguments.TryGetProperty("input_images", out _));
    }

    [TestMethod]
    public void ImageGeneration_ExplainsLimitsAndHandlesMissingDetails()
    {
        var item = new ThreadItem.ImageGenerationThreadItem
        {
            Status = "failed",
            Failure = new ImageGenerationFailure { Type = "usageLimitExceeded", LimitId = "image_gen", ResetsAt = 1_893_456_000 },
        };

        var result = CodexCliToolCalls.Result(item)!;
        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "Usage limit exceeded");
        StringAssert.Contains(result.Error, "image_gen");
        StringAssert.Contains(result.Error, "2030-01-01 00:00:00 UTC");

        item.Failure = new ImageGenerationFailure { Type = "otherFailure", ResetsAt = long.MaxValue };
        StringAssert.Contains(CodexCliToolCalls.Result(item)!.Error, "otherFailure");
        item.Failure = new ImageGenerationFailure();
        Assert.AreEqual("The image could not be generated.", CodexCliToolCalls.Result(item)!.Error);
    }

    [TestMethod]
    public void MultimodalResults_KeepTextAndSummarizeMedia()
    {
        var mcp = new ThreadItem.McpToolCallThreadItem
        {
            Status = McpToolCallStatus.Completed,
            Result = new McpToolCallResult
            {
                Content = [
                    JsonSerializer.SerializeToElement(new { type = "text", text = "Answer" }),
                    JsonSerializer.SerializeToElement(new { type = "image", data = "base64" }),
                    JsonSerializer.SerializeToElement(new { type = "audio", data = "base64" }),
                ],
            },
        };
        var dynamicCall = new ThreadItem.DynamicToolCallThreadItem
        {
            Status = DynamicToolCallStatus.Completed,
            ContentItems = [
                new DynamicToolCallOutputContentItem.InputTextDynamicToolCallOutputContentItem { Text = "Answer" },
                new DynamicToolCallOutputContentItem.InputImageDynamicToolCallOutputContentItem { ImageUrl = "data:image/png;base64,..." },
                new DynamicToolCallOutputContentItem.InputAudioDynamicToolCallOutputContentItem { AudioUrl = "data:audio/wav;base64,..." },
            ],
        };

        foreach (var item in new ThreadItem[] { mcp, dynamicCall })
        {
            var text = (AgentToolResultItem.Text)CodexCliToolCalls.Result(item)!.Items.Single();
            Assert.AreEqual("Answer\n[image]\n[audio]", text.Value);
        }
    }
}
