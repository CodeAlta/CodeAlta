using System.Text.Json;
using CodeAlta.Desktop.Browser;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class BrowserScriptWorldTests
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

    [TestMethod]
    public async Task ACall_GetsTheAnswerOfItsOwnNumber_OrItsError()
    {
        var posted = new List<string>();
        await using var world = BrowserScriptWorld.Over((message, _) => { posted.Add(message); return ValueTask.CompletedTask; });

        var first = world.CallAsync("snapshot", "{}", Long, CancellationToken.None);
        var second = world.CallAsync("click", """{"uid":"e1"}""", Long, CancellationToken.None);
        Assert.HasCount(2, posted);
        using (var request = JsonDocument.Parse(posted[1]))
        {
            Assert.AreEqual("click", request.RootElement.GetProperty("name").GetString());
            Assert.AreEqual("e1", request.RootElement.GetProperty("args").GetProperty("uid").GetString());
        }

        world.Receive($$"""{"__codealtaAnswer":{{Id(posted[1])}},"error":"stale"}""");
        world.Receive($$"""{"__codealtaAnswer":{{Id(posted[0])}},"json":"[1,2]"}""");
        Assert.AreEqual(new BrowserWorldAnswer("[1,2]", null), await first);
        Assert.AreEqual(new BrowserWorldAnswer(null, "stale"), await second);
    }

    [TestMethod]
    public async Task ADocumentLeft_EndsTheCallsThatWait_AndACallWithoutAnswerEndsInTime()
    {
        await using var world = BrowserScriptWorld.Over((_, _) => ValueTask.CompletedTask);

        var waiting = world.CallAsync("click", "{}", Long, CancellationToken.None);
        world.AbandonCalls();
        Assert.AreEqual("The page navigated before it answered.", (await waiting).Error);

        Assert.AreEqual(new BrowserWorldAnswer(null, "timeout"), await world.CallAsync("click", "{}", TimeSpan.FromMilliseconds(20), CancellationToken.None));
    }

    [TestMethod]
    public async Task AWordOfTheScript_ReachesItsListener_AndTheLastOneUnheardWaitsForTheFirst()
    {
        await using var world = BrowserScriptWorld.Over((_, _) => ValueTask.CompletedTask);
        var heard = new List<string>();

        world.Receive("""{"ready":1}""");
        world.Receive("""{"ready":2}""");
        world.Receive("""{"__codealtaAnswer":99,"json":null}""");
        world.Listen(heard.Add);
        world.Receive("""{"annotation":"a"}""");

        CollectionAssert.AreEqual(new[] { """{"ready":2}""", """{"annotation":"a"}""" }, heard, "an answer is no word of the script");
    }

    private static long Id(string request)
    {
        using var document = JsonDocument.Parse(request);
        return document.RootElement.GetProperty("id").GetInt64();
    }
}
