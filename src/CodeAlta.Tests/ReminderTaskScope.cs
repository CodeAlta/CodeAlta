using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace CodeAlta.Tests;

internal sealed class ReminderTaskScope
{
    private readonly ConcurrentQueue<Task> _tasks = new();
    private readonly ConcurrentQueue<Action> _releases = new();
    private readonly ConcurrentQueue<Exception> _permanentFailures = new();

    public T Track<T>(T task) where T : Task { _tasks.Enqueue(task); return task; }
    public void RecordFailure(Exception error) => _permanentFailures.Enqueue(error);

    public TaskCompletionSource<bool> Gate()
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Track(gate.Task);
        _releases.Enqueue(() => gate.TrySetResult(true));
        return gate;
    }

    public TaskCompletionSource<Task> Publication(Task original, bool pending = false)
    {
        var publication = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        Track(publication.Task);
        _releases.Enqueue(() => publication.TrySetResult(original));
        if (!pending) publication.TrySetResult(original);
        return publication;
    }

    public Task Original(string outcome, Exception? expected) => Track(outcome switch
    {
        "success" => Task.CompletedTask,
        "canceled" => Task.FromCanceled(new CancellationToken(true)),
        "fault" or "faulted-oce" or "nested" => Task.FromException(expected ?? throw new AssertFailedException("Missing synthetic error.")),
        _ => throw new AssertFailedException("Unknown original outcome: " + outcome),
    });

    public static Exception? Failure(string outcome, string name) => outcome switch
    {
        "fault" or "worker" or "release-fault" or "publication-fault" or "sync-fault" => new InvalidOperationException(name),
        "oce" or "faulted-oce" or "sync-oce" => new OperationCanceledException(name),
        "nested" or "sync-nested" => new AggregateException(new InvalidOperationException(name),
            new AggregateException(new OperationCanceledException("nested"))),
        _ => null,
    };

    public static void AssertCancellation(Exception? error)
        => Assert.AreEqual(new CancellationToken(true), Assert.IsInstanceOfType<OperationCanceledException>(error).CancellationToken);

    public static void AssertOriginal(Task original, Exception? error, string outcome, Exception? expected)
    {
        if (outcome == "canceled") AssertCancellation(error);
        else Assert.AreSame(outcome == "success" ? null : expected, error);
        Assert.AreEqual(outcome == "canceled", original.IsCanceled);
        Assert.AreEqual(outcome is "fault" or "faulted-oce" or "nested", original.IsFaulted);
    }

    public static void AssertAggregate(Exception? error, params Exception[] expected)
    {
        var aggregate = Assert.IsInstanceOfType<AggregateException>(error);
        Assert.AreEqual(expected.Length, aggregate.InnerExceptions.Count);
        for (var index = 0; index < expected.Length; index++)
            Assert.AreSame(expected[index], aggregate.InnerExceptions[index]);
    }

    public Task<Exception?> ObserveAsync(Task task) => Track(ObserveCoreAsync(task));

    private async Task<Exception?> ObserveCoreAsync(Task task)
    {
        try
        {
            var bounded = Track(task.WithinAsync(TestTime.Seconds(5)));
            await bounded.ConfigureAwait(false);
            return null;
        }
        catch (TimeoutException error)
        {
            // A timeout in body, context or either teardown pass permanently fails this scope.
            // Later completion can observe an original, but never rehabilitates this evidence.
            RecordFailure(error);
            if (task.IsCompleted)
            {
                try { await task.ConfigureAwait(false); }
                catch (Exception) { }
            }
            throw;
        }
        catch (Exception) when (task.IsCompleted)
        {
            try { await task.ConfigureAwait(false); }
            catch (Exception original) { return original; }
            return null;
        }
    }

    public Task<Exception?[]> ObserveManyAsync(params Task[] tasks) => Track(ObserveManyCoreAsync(tasks));

    private async Task<Exception?[]> ObserveManyCoreAsync(Task[] tasks)
    {
        List<Task<Exception?>> observers = [];
        foreach (var task in tasks) observers.Add(ObserveAsync(task));
        // All independent five-second observers exist before this sole aggregate site.
        var aggregate = Track(Task.WhenAll(observers));
        return await aggregate.ConfigureAwait(false);
    }

    public async Task FinishAsync()
    {
        foreach (var release in _releases) release();
        var first = _tasks.ToArray();
        Exception? firstError = null;
        try { await ObserveManyAsync(first).ConfigureAwait(false); }
        catch (Exception error) { firstError = error; }
        // Include any inert signal/publication registered by a callback during the first pass.
        foreach (var release in _releases) release();
        var second = _tasks.ToArray();
        Exception? secondError = null;
        try { await ObserveManyAsync(second).ConfigureAwait(false); }
        catch (Exception error) { secondError = error; }
        List<Exception> failures = [.. _permanentFailures];
        if (firstError is not null and not TimeoutException) failures.Add(firstError);
        if (secondError is not null and not TimeoutException) failures.Add(secondError);
        if (!first.All(static task => task.IsCompleted) || !second.All(static task => task.IsCompleted))
            failures.Add(new AssertFailedException("Retained originals/wrappers did not terminate; no release evidence."));
        if (failures.Count == 1) ExceptionDispatchInfo.Throw(failures[0]);
        if (failures.Count > 1) throw new AggregateException(failures);
        // No actual resource is released by these fixtures. Finish itself is awaited by the
        // caller's finally, not inserted into the collection it would have to join.
    }
}
