using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.CodeMode;
using CodeAlta.LiveTool.Scripts;

namespace CodeAlta.Tests;

[TestClass]
public sealed class ToolScriptBindingCollisionTests
{
    [TestMethod]
    public async Task ServerAndLeafCollisions_AreIndependentOfOrder_AndCallTheOriginalTools()
    {
        AgentToolSpec[] specs =
        [
            Tool("one", "my-server", "get-item") with { Idempotent = true },
            Tool("two", "my-server", "get_item"),
            Tool("three", "my_server", "get-item"),
            Tool("four", "my_server", "other"),
            Tool("get-item"),
            Tool("get_item"),
            Tool("read-file"),
        ];
        var binding = Bind(specs);
        var paths = Paths(binding);
        Assert.HasCount(specs.Length, paths);
        var first = paths["one"].Split('.');
        var second = paths["two"].Split('.');
        var third = paths["three"].Split('.');
        Assert.AreEqual(first[1], second[1]);
        Assert.AreNotEqual(first[1], third[1]);
        StringAssert.StartsWith(first[1], "my_server_");
        StringAssert.StartsWith(third[1], "my_server_");
        Assert.AreNotEqual(first[2], second[2]);
        StringAssert.StartsWith(first[2], "get_item_");
        StringAssert.StartsWith(second[2], "get_item_");
        Assert.AreEqual("get_item", third[2]);
        Assert.AreEqual("tools." + first[2], paths["get-item"]);
        Assert.AreEqual("tools." + second[2], paths["get_item"]);
        Assert.AreEqual("tools.read_file", paths["read-file"]);
        Assert.IsTrue(binding.IsIdempotent(paths["one"]));
        Assert.IsFalse(binding.IsIdempotent(paths["two"]));
        foreach (var permutation in new AgentToolSpec[][] { [.. specs.Reverse()], [.. specs.Skip(1), specs[0]], [.. specs.OrderBy(s => s.Name, StringComparer.Ordinal)] })
        {
            CollectionAssert.AreEquivalent(paths.ToArray(), Paths(Bind(permutation)).ToArray());
        }

        await AssertCallableAsync(binding);
    }

    [TestMethod]
    public async Task SensitiveNamesAndUnusualCharacters_AreSafeAtBothLevels()
    {
        string[] names = ["constructor", "__proto__", "prototype", "toString", "valueOf", "hasOwnProperty", "default", "class", "delete", "return", "await", "then", "toJSON"];
        string[] raw = [.. names, "123", "_123", "工具", "🖥", "!@", "a.b/c", "9-tools"];
        var binding = Bind([.. raw.Select((name, i) => Tool("alias" + i, name, name))]);
        Assert.HasCount(raw.Length, binding.Functions);
        foreach (var function in binding.Functions)
        {
            var parts = function.Path.Split('.');
            Assert.HasCount(3, parts);
            foreach (var identifier in parts.Skip(1))
            {
                Assert.IsTrue(CodeModeNames.IsIdentifier(identifier), identifier);
                CollectionAssert.DoesNotContain(names, identifier);
            }
        }

        await AssertCallableAsync(binding);
    }

    [TestMethod]
    public async Task ARealNameMatchingAGeneratedSuffix_RetainsItsCleanPath()
    {
        var left = Tool("get-item");
        var right = Tool("get_item");
        var generated = Paths(Bind([left, right]))[left.Name];
        var extra = Tool(generated["tools.".Length..]);
        var binding = Bind([left, right, extra]);
        Assert.HasCount(3, binding.Functions);
        Assert.AreEqual(generated, Paths(binding)[extra.Name]);
        CollectionAssert.AreEquivalent(Paths(binding).ToArray(), Paths(Bind([extra, right, left])).ToArray());
        await AssertCallableAsync(binding);
    }

    private static AgentToolSpec Tool(string name, string? server = null, string? raw = null)
        => new(name, name, default) { Group = server, ScriptName = raw };

    private static ToolScriptBinding Bind(AgentToolSpec[] tools) => new(new CodeModeEchoTools(tools), []);

    private static Dictionary<string, string> Paths(ToolScriptBinding binding)
        => binding.Functions.ToDictionary(f => f.Description!, f => f.Path, StringComparer.Ordinal);

    private static async Task AssertCallableAsync(ToolScriptBinding binding)
    {
        var host = new CodeModeHost(new CodeModeApi(binding.Functions), new CodeModeScriptCache());
        var calls = string.Join(", ", binding.Functions.Select(f => f.Path + "({})"));
        var result = await host.RunAsync(CodeModeSource.Prepare($"return await Promise.all([{calls}]);"), binding);
        Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
        using var values = JsonDocument.Parse(result.ValueJson!);
        CollectionAssert.AreEqual(binding.Functions.Select(f => f.Description).ToArray(), values.RootElement.EnumerateArray().Select(v => v.GetString()).ToArray());
    }
}

internal sealed class CodeModeEchoTools(params AgentToolSpec[] specs) : IAgentRunToolInvoker
{
    public IReadOnlyList<AgentToolSpec> ListTools() => specs;

    public Task<AgentToolResult> InvokeAsync(AgentNestedToolCall call, CancellationToken cancellationToken)
        => Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text(call.ToolName)]));
}
