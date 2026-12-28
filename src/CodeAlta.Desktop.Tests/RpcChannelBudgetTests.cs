using System.Reflection;
using CodeAlta.Desktop.Rpc;
using NeoAstra.Rpc;

namespace CodeAlta.Desktop.Tests;

/// <summary>The channels the services of the window offer the page, which has a budget for them.</summary>
[TestClass]
public sealed class RpcChannelBudgetTests
{
    /// <summary>
    /// The channels the page may hold at once. The calls of plugin canvases (<c>alta.rpc</c>) ride the single
    /// <c>canvases.watch</c> channel instead of adding channels, so that the budget does not grow with plugins. The answer
    /// of a side question (<c>sideQuestion.ask</c>) is the channel of its panel: one at a time per session, for as long as it
    /// streams. A shell command of the prompt (<c>shellCommands.run</c>) holds a channel while it runs, four at most per session.
    /// A measurement of the disk usage (<c>diskUsage.scan</c>) holds one while it runs, and so does a clean of build output
    /// (<c>diskUsage.clean</c>), one at a time, which may outlast the time a request may take. The artifacts a command asks
    /// to show (<c>artifacts.watch</c>) are one channel of the page, the forty-first: the budget went from 40 to 48 with it.
    /// Prompt snippets (<c>snippets.watch</c>) are one channel of the page, the forty-second.
    /// Self-update download and install progress (<c>appUpdate.watch</c>) is one channel of the page, the forty-third.
    /// Session scenes live invalidations (<c>scenes.watch</c>) are one channel of the page, the forty-fourth.
    /// A page of the git history (<c>projectGit.history</c>) holds one while git prints it, one at a time per Git tab: the forty-fifth.
    /// What the budget keeps away from is what the host lets one page hold (<c>MaximumChannelsPerSession</c>, 512), far above.
    /// </summary>
    private const int PageBudget = 48;

    /// <summary>The channel methods the services offer today. A new one takes room from the budget: count it here.</summary>
    private const int Offered = 45;

    [TestMethod]
    public void TheChannelsOfTheServices_AreCounted_AndStayWithinThePageBudget()
    {
        var channels = typeof(ReviewsService).Assembly.GetTypes()
            .Where(static type => type.GetCustomAttribute<NeoRpcServiceAttribute>() is not null)
            .SelectMany(static type => type.GetMethods(BindingFlags.Instance | BindingFlags.Public))
            .Where(static method => method.GetCustomAttribute<NeoRpcMethodAttribute>() is not null
                && method.ReturnType.IsGenericType && method.ReturnType.GetGenericTypeDefinition() == typeof(NeoRpcChannel<>))
            .Select(static method => method.DeclaringType!.Name + "." + method.Name)
            .ToArray();

        Assert.AreEqual(Offered, channels.Length, "A channel was added or removed: " + string.Join(", ", channels.Order(StringComparer.Ordinal)));
        Assert.IsLessThanOrEqualTo(PageBudget, channels.Length);
    }
}
