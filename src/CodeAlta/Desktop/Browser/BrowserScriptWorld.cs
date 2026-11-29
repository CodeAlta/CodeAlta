using System.Collections.Concurrent;
using System.Text.Json;
using NeoAstra;

namespace CodeAlta.Desktop.Browser;

/// <summary>What a call of a script world answered: its value as JSON, or why it failed.</summary>
/// <param name="Json">The value as JSON text; <c>null</c> for a value that was <c>undefined</c> or <c>null</c>.</param>
/// <param name="Error">Why the call failed, or null when it did not.</param>
internal sealed record BrowserWorldAnswer(string? Json, string? Error);

/// <summary>
/// A JavaScript world of CodeAlta in the documents of a browser view, on the isolated script worlds of NeoAstra: the
/// page shares the document with it but sees neither its functions nor its channel to the host.
/// </summary>
/// <remarks>
/// <para>
/// The host never sends script. A call is a message with the name of a function the world's own script declares in
/// <c>__codealtaWorldCalls</c> and its arguments as JSON, so a Content-Security-Policy of the page that forbids
/// <c>eval</c> does not stop it. What the script posts by itself, which is not an answer, is a message.
/// </para>
/// <para>
/// A world is opened before the view loads its first document, because a binding reaches a script from the next
/// document on. Every member is used on the thread of the windows.
/// </para>
/// </remarks>
internal sealed class BrowserScriptWorld : IAsyncDisposable
{
    /// <summary>The name of the channel of a world in its documents.</summary>
    internal const string ChannelName = "__codealtaChannel";

    /// <summary>The longest message that is read, in UTF-16 units.</summary>
    internal const int MaximumMessageLength = 4 * 1024 * 1024;

    // Runs after the script of the world: it answers the calls of the host.
    private const string Dispatcher = """

        (function () {
          const channel = globalThis.__codealtaChannel;
          const post = value => channel.postMessage(JSON.stringify(value));
          channel.addEventListener('message', async event => {
            let request;
            try { request = JSON.parse(event.data); } catch (_) { return; }
            if (!request || typeof request.id !== 'number') return;
            try {
              const calls = globalThis.__codealtaWorldCalls;
              if (!calls || !Object.prototype.hasOwnProperty.call(calls, request.name)) throw new Error('This document has no ' + request.name + '.');
              const value = await calls[request.name](request.args);
              let json = null;
              try { json = value === undefined ? null : JSON.stringify(value); } catch (_) { json = JSON.stringify(String(value)); }
              post({ __codealtaAnswer: request.id, json: json === undefined ? null : json });
            } catch (error) {
              post({ __codealtaAnswer: request.id, error: String(error && error.message || error) });
            }
          });
        })();
        """;

    private readonly ConcurrentDictionary<long, TaskCompletionSource<BrowserWorldAnswer>> _calls = new();
    // What posts a message to the documents of the world, and what removes the world from them.
    private Func<string, CancellationToken, ValueTask>? _post;
    private IAsyncDisposable? _script;
    private Action<string>? _message;
    private string? _unheard;
    private long _sequence;
    private bool _disposed;

    private BrowserScriptWorld()
    {
    }

    /// <summary>A world whose messages go through <paramref name="post"/>, and come with <see cref="Receive"/>: for tests.</summary>
    /// <param name="post">Posts a message to the documents of the world.</param>
    internal static BrowserScriptWorld Over(Func<string, CancellationToken, ValueTask> post)
    {
        ArgumentNullException.ThrowIfNull(post);
        return new BrowserScriptWorld { _post = post };
    }

    /// <summary>Opens a world in the documents a view loads from now on.</summary>
    /// <param name="view">The view, which has not loaded a document yet.</param>
    /// <param name="name">The name of the world.</param>
    /// <param name="script">The script of the world, which runs at the start of each document of the main frame.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The world.</returns>
    /// <exception cref="NotSupportedException">The engine of this system has no script worlds with a channel.</exception>
    internal static async ValueTask<BrowserScriptWorld> OpenAsync(global::NeoAstra.NeoAstra view, string name, string script, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(script);
        var world = new BrowserScriptWorld();
        var added = await view.AddScriptAsync(script + Dispatcher, new NeoScriptOptions
        {
            IsolatedWorld = true,
            WorldName = name,
            BindingName = ChannelName,
            MainFrameOnly = true,
            MessageHandler = (_, message) => world.Receive(message.Message),
        }, cancellationToken);
        world._script = added;
        world._post = async (message, token) => await added.PostMessageAsync(message, token);
        return world;
    }

    /// <summary>
    /// Listens to what the script of the world posts by itself. The last message that nobody heard, such as the first
    /// word of a document that loaded before anyone listened, is given at once.
    /// </summary>
    /// <param name="handler">Called on the thread of the windows with each message.</param>
    internal void Listen(Action<string> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _message += handler;
        if (_unheard is not { } unheard) return;
        _unheard = null;
        handler(unheard);
    }

    /// <summary>Stops listening.</summary>
    /// <param name="handler">The handler given to <see cref="Listen"/>.</param>
    internal void Unlisten(Action<string> handler) => _message -= handler;

    /// <summary>
    /// Calls a function of the world in the document of the main frame and gives what it answers, a promise once it
    /// settles. A document that goes away meanwhile ends the call with <see cref="AbandonCalls"/> or the timeout.
    /// </summary>
    /// <param name="name">The name of the function in <c>__codealtaWorldCalls</c>.</param>
    /// <param name="argumentsJson">Its argument, as JSON.</param>
    /// <param name="timeout">How long the answer is waited for.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <returns>The answer; an error <c>timeout</c> when none came.</returns>
    internal async Task<BrowserWorldAnswer> CallAsync(string name, string argumentsJson, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(argumentsJson);
        ObjectDisposedException.ThrowIf(_disposed || _post is null, this);
        var id = Interlocked.Increment(ref _sequence);
        var answer = new TaskCompletionSource<BrowserWorldAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        _calls[id] = answer;
        try
        {
            await _post($$"""{"id":{{id}},"name":{{JsonSerializer.Serialize(name)}},"args":{{argumentsJson}}}""", cancellationToken);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);
            try
            {
                return await answer.Task.WaitAsync(limit.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new BrowserWorldAnswer(null, "timeout");
            }
        }
        finally
        {
            _calls.TryRemove(id, out _);
        }
    }

    /// <summary>Ends the calls that wait for a document that is being left: it will not answer them.</summary>
    internal void AbandonCalls()
    {
        foreach (var call in _calls.Values) call.TrySetResult(new BrowserWorldAnswer(null, "The page navigated before it answered."));
        _unheard = null;
    }

    /// <summary>Removes the script of the world and ends what waits for it.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        AbandonCalls();
        _message = null;
        if (_script is { } script) await script.DisposeAsync();
    }

    /// <summary>Takes a message a document of the world posted: the answer to a call, or a word of its script.</summary>
    /// <param name="text">The message.</param>
    internal void Receive(string text)
    {
        if (_disposed || text.Length > MaximumMessageLength) return;
        if (TryAnswer(text)) return;
        if (_message is { } message) message(text);
        else _unheard = text;
    }

    private bool TryAnswer(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("__codealtaAnswer", out var id) || !id.TryGetInt64(out var number)) return false;
            if (_calls.TryGetValue(number, out var call))
            {
                call.TrySetResult(root.TryGetProperty("error", out var error) ? new BrowserWorldAnswer(null, error.GetString() ?? "The call failed.")
                    : new BrowserWorldAnswer(root.TryGetProperty("json", out var json) && json.ValueKind == JsonValueKind.String ? json.GetString() : null, null));
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
