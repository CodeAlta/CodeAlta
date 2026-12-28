using System.Reflection;
using CodeAlta.Agent;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Orchestration.Runtime.Plugins;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Orchestration.Tests;

public sealed partial class SessionRuntimeForwardingLifetimeTests
{
    [TestMethod]
    public Task PluginEvents_ReachObserversOneAtATimeInTheOrderOfTheSession() => Fixture.Run(async f =>
    {
        await f.Wait(f.Runtime.EnsureCoordinatorSessionAsync(f.Session, f.Options));
        var plugin = new OrderObserverPlugin();
        await using var manager = new PluginRuntimeManager();
        var started = await f.Wait(manager.StartAsync(new PluginRuntimeManagerOptions
        {
            GlobalRoot = f.GlobalRoot,
            IsHeadless = true,
            BuiltIns = [new BuiltInPluginDefinition
            {
                Id = "order-observer", DisplayName = "Synthetic order observer",
                PluginType = typeof(OrderObserverPlugin), Factory = () => plugin,
            }],
        }).AsTask());
        Assert.AreEqual(1, started.ActivePlugins.Count, string.Join("; ", started.Diagnostics.Select(static diagnostic => diagnostic.Message)));
        var observerProperty = typeof(SessionRuntimeService).GetProperty("PluginEventObserver", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var prior = observerProperty.GetValue(f.Runtime);
        observerProperty.SetValue(f.Runtime, new RuntimePluginAgentEventObserver(manager, static (_, failure) => ValueTask.FromException(failure)));
        try
        {
            var post = ParentEventPoster(f, static _ => { });
            AgentEvent Completed(string content) => new AgentContentCompletedEvent(f.Provider.Descriptor.ProviderId,
                f.Session.SessionId, DateTimeOffset.UtcNow, null, AgentContentKind.Assistant, content, null, content);

            var first = f.Track(post(Completed(OrderObserverPlugin.Held)));
            await f.Ready(plugin.Entered.Task);
            var second = f.Track(post(Completed("second")));
            // A mailbox query joins the second event: it is published, and only its observation can still be waiting.
            await f.Wait(f.Runtime.GetCurrentStateAsync(f.Session.SessionId));
            await Task.Delay(200);
            CollectionAssert.AreEqual(new[] { OrderObserverPlugin.Held }, plugin.Seen());
            Assert.IsFalse(second.IsCompleted);

            plugin.Release.TrySetResult();
            await f.Wait(first);
            await f.Wait(second);
            CollectionAssert.AreEqual(new[] { OrderObserverPlugin.Held, "second" }, plugin.Seen());

            // Nothing is held here: events that finish together reach the plugin as the session published them.
            var expected = Enumerable.Range(0, 200).Select(static index => "burst-" + index).ToArray();
            var burst = expected.Select(content => f.Track(post(Completed(content)))).ToArray();
            await f.Wait(Task.WhenAll(burst));
            CollectionAssert.AreEqual(expected, plugin.Seen().Skip(2).ToArray());
        }
        finally
        {
            plugin.Release.TrySetResult();
            observerProperty.SetValue(f.Runtime, prior);
        }
    });

    private sealed class OrderObserverPlugin : PluginBase
    {
        internal const string Held = "held";
        private readonly object _gate = new();
        private readonly List<string> _seen = [];
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal string[] Seen() { lock (_gate) return [.. _seen]; }

        public override async ValueTask OnAgentEventAsync(PluginAgentEventContext context, CancellationToken cancellationToken = default)
        {
            if (context.Event is not AgentContentCompletedEvent completed) return;
            lock (_gate) _seen.Add(completed.Content);
            if (completed.Content != Held) return;
            Entered.TrySetResult();
            await Release.Task;
        }
    }
}
