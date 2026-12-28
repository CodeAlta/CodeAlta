using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CodeAlta.Plugins.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using XenoAtom.Logging;

namespace CodeAlta.Plugin.Mobile;

/// <summary>What the server of the mobile view serves, and with what.</summary>
internal sealed record MobileServerOptions
{
    /// <summary>Gets the port on the loopback address.</summary>
    public required int Port { get; init; }

    /// <summary>Gets who may use the view: the pairing token of the QR code, and the key of each phone.</summary>
    public required MobileAccess Access { get; init; }

    /// <summary>Gets whether to use the developer instance's cookie on the shared hostname.</summary>
    public bool IsDeveloper { get; init; }

    /// <summary>Gets whether the publication requires secure cookies even when a proxy rewrites its headers. Defaults to secure.</summary>
    public Func<bool> RequireSecureCookies { get; init; } = static () => true;

    /// <summary>Gets the host names the requests may name, beside the loopback ones: the name of this computer on the tailnet, with its port.</summary>
    public required Func<IReadOnlyCollection<string>> Hosts { get; init; }

    /// <summary>Gets the id of the page in this run, which the check of the owner's address compares.</summary>
    public string PageId { get; init; } = "";

    /// <summary>Gets the files of the application's page, where the page of the phones is.</summary>
    public required IPluginAppFileService Files { get; init; }

    /// <summary>Gets the sessions the phone sees.</summary>
    public required MobileSessions Sessions { get; init; }

    /// <summary>Gets what the phone does through alta.</summary>
    public required MobileApi Api { get; init; }

    /// <summary>Gets the questions and the review requests of the sessions, which the phone answers.</summary>
    public required MobileAsks Asks { get; init; }

    /// <summary>Gets what the sessions ask permission for, which the phone answers.</summary>
    public required MobilePermissions Permissions { get; init; }

    /// <summary>Gets the live state of the sessions.</summary>
    public required MobileLive Live { get; init; }

    /// <summary>Gets the search of this computer's sessions, with or without a conversation index.</summary>
    public required MobileSearch Search { get; init; }

    /// <summary>Gets Web Push delivery for installed apps; null when the host does not provide it.</summary>
    public MobilePush? Push { get; init; }

    /// <summary>Gets the host's confined, opt-in machine router; null in a local-only fixture.</summary>
    public MobileMachines? Machines { get; init; }

    /// <summary>Gets whether the tasks and the plans of this computer are served: not by a node, whose page has no commands for them.</summary>
    public bool WorkItems { get; init; } = true;

    /// <summary>Gets the log of the plugin.</summary>
    public required XenoAtom.Logging.Logger Logger { get; init; }
}

/// <summary>
/// The in-process HTTP server of the mobile view. It listens on the loopback address only: other devices reach it through
/// Tailscale Serve, which terminates TLS and forwards to it. It serves the page of the phones from the files of the
/// application's page, and its API to the phones that signed in with the pairing token of the QR code, each with a key of its own.
/// </summary>
internal sealed partial class MobileServer : IAsyncDisposable
{
    /// <summary>The cookie a phone signs in with.</summary>
    internal const string CookieName = "alta_mobile";

    // @law: this path answers without a key, so it says nothing but which page this is.
    internal const string ReachPath = "/api/reach";

    /// <summary>What the page of the phones may do: its own scripts and requests, inline styles (the diagrams), nothing else.</summary>
    internal const string PagePolicy = "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self' data:; "
        + "connect-src 'self'; manifest-src 'self'; worker-src 'self'; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    // A diagram is Mermaid's SVG, never trusted: no script, no request, nothing but its own inline styles and images.
    private const string DiagramPolicy = "default-src 'none'; style-src 'unsafe-inline'; img-src data:; font-src data:; sandbox";
    private const long MaximumBody = 1024 * 1024;

    // A prompt and its files: 64 MB of files, as base64, with the text around them.
    private const long MaximumPromptBody = 90L * 1024 * 1024;
    private const long MaximumDiagram = 4 * 1024 * 1024;

    private readonly MobileServerOptions _options;
    private readonly MobileDiagrams _diagrams = new();
    private readonly SemaphoreSlim _uploads = new(1, 1);
    private WebApplication? _app;
    private readonly CancellationTokenSource _following = new();
    private Task _changes = Task.CompletedTask;

    internal MobileServer(MobileServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <summary>Gets the port on the loopback address.</summary>
    internal int Port => _options.Port;

    // Cookies are scoped by hostname and path, not by port.
    private string PhoneCookieName => _options.IsDeveloper ? "alta_mobile_dev" : CookieName;

    /// <summary>Starts listening.</summary>
    /// <exception cref="IOException">The port is used by another program.</exception>
    internal async Task StartAsync(CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ApplicationName = "CodeAlta.Mobile", ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Listen(IPAddress.Loopback, _options.Port);
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = MaximumDiagram;
        });
        builder.Services.AddSingleton<IHostLifetime, QuietLifetime>();
        // A page of a timeline is many times smaller compressed, on a phone that may be far from this computer. The live stream is not compressed.
        builder.Services.AddResponseCompression(compression => compression.MimeTypes = ["application/json"]);
        var app = builder.Build();
        app.Use(GuardAsync);
        app.UseResponseCompression();
        app.Use(AllowPromptBodyAsync);
        Map(app);
        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        _app = app;
        if (_options.Machines is { } machines) _changes = FollowMachinesAsync(machines);
    }

    private async Task FollowMachinesAsync(MobileMachines machines)
    {
        try { await machines.FollowAsync(_following.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_following.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _options.Logger.Warn("Mobile: the machine subscription ended.");
        }
    }

    /// <summary>Closes the live streams: a phone that connects again signs in again, with a key of now.</summary>
    internal void Disconnect() => _options.Live.CloseListeners();

    private void Map(WebApplication app)
    {
        // The page and its files, from the build of the application: hashed names never change, the rest is read each time.
        app.MapGet("/", (HttpContext context, CancellationToken ct) => FileAsync(context, "mobile.html", PagePolicy, ct));
        app.MapGet("/sw.js", (HttpContext context, CancellationToken ct) => FileAsync(context, "mobile/sw.js", null, ct));
        app.MapGet("/assets/{**file}", (HttpContext context, string file, CancellationToken ct) => FileAsync(context, "assets/" + file, null, ct));
        app.MapGet("/mobile/{**file}", (HttpContext context, string file, CancellationToken ct) => FileAsync(context, "mobile/" + file, null, ct));

        // The phone signs in with the pairing token of the QR code, which it read from the address (its fragment, or its query
        // behind a network whose sign-in loses the fragment: see MobilePlugin.Status), and gets a key of its own: its cookie, and
        // what it keeps to sign in again (an installed app does not share the browser's cookies). It signs in again with that key.
        app.MapPost("/api/login", async (HttpContext context, CancellationToken ct) =>
        {
            var body = await BodyAsync(context.Request, ct).ConfigureAwait(false);
            if (body is null || await _options.Access.SignInAsync(MobileAlta.Text(body, "token"), ct).ConfigureAwait(false) is not { } key) return Results.Unauthorized();
            var https = context.Request.Headers.Origin.ToString().StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            context.Response.Cookies.Append(PhoneCookieName, key, new CookieOptions
            {
                HttpOnly = true, SameSite = SameSiteMode.Strict,
                Secure = _options.RequireSecureCookies() || https || !IsLoopback(context.Request.Host.Host), Path = "/", MaxAge = TimeSpan.FromDays(30),
            });
            return Json(new JsonObject { ["key"] = key });
        });

        app.MapGet(ReachPath, () => Results.Text(_options.PageId));

        var api = app.MapGroup("/api").AddEndpointFilter(async (invocation, next) =>
        {
            var context = invocation.HttpContext;
            if (!Authorized(context)) return Results.Unauthorized();
            if (context.Request.Path.StartsWithSegments("/api/sessions") && context.Request.RouteValues["id"] is string id)
            {
                if (await LocalMoveAsync(id, context.RequestAborted).ConfigureAwait(false) is { } moved) return moved;
                if (HttpMethods.IsPost(context.Request.Method) && context.GetEndpoint()?.Metadata.GetMetadata<AllowArchivedWrite>() is null
                    && await _options.Sessions.FindAsync(id, context.RequestAborted).ConfigureAwait(false) is { } session && MobileSessions.IsArchived(session))
                    return ArchivedWrite();
            }
            return await next(invocation).ConfigureAwait(false);
        });
        api.MapGet("/push", () => _options.Push is { } push
            ? Json(new JsonObject { ["publicKey"] = push.PublicKey }) : Results.NotFound());
        api.MapPost("/push/subscription", async (HttpContext context, CancellationToken ct) =>
            _options.Push is { } push && await push.SubscribeAsync(Phone(context)!, await BodyAsync(context.Request, ct).ConfigureAwait(false), ct).ConfigureAwait(false)
                ? Results.NoContent() : Invalid());
        api.MapPost("/push/unsubscribe", async (HttpContext context, CancellationToken ct) =>
        {
            if (_options.Push is { } push) await push.UnsubscribeAsync(Phone(context)!, ct).ConfigureAwait(false);
            return Results.NoContent();
        });
        // A project repeated for each one the phone keeps to: ?project=a&project=b.
        api.MapGet("/machines", async (CancellationToken ct) => _options.Machines is { } machines
            ? Json(await machines.ListAsync(ct).ConfigureAwait(false)) : Results.NotFound());
        api.MapGet("/sessions", async (string? machine, int? offset, int? limit, string[]? project, CancellationToken ct) =>
            Json(_options.Machines is { } machines
                ? await machines.SessionsAsync(machine, offset ?? 0, limit ?? MobileSessions.DefaultPageSize, project, ct).ConfigureAwait(false)
                : machine is null or MobileMachines.Local ? await _options.Sessions.ListAsync(offset ?? 0, limit ?? MobileSessions.DefaultPageSize, project, ct).ConfigureAwait(false) : null));
        MapMachines(api);
        // The search of this computer's sessions, of the projects the phone keeps to: ?q=words&project=a&project=b.
        api.MapGet("/search", async (string? q, string[]? project, CancellationToken ct) =>
            Json(await _options.Search.SearchAsync(q, project, ct).ConfigureAwait(false)));
        if (_options.WorkItems) MapWorkItems(api);
        api.MapGet("/sessions/{id}", async (string id, CancellationToken ct) => Json(await _options.Sessions.GetAsync(id, ct).ConfigureAwait(false)));
        api.MapGet("/sessions/{id}/events", async (string id, long? since, CancellationToken ct) =>
            Json(await _options.Sessions.EventsAsync(id, Math.Max(0, since ?? 0), ct).ConfigureAwait(false)));
        // The timeline from its end: the phone opens a session on its latest events, and reads older ones as it scrolls up.
        api.MapGet("/sessions/{id}/events/latest", async (string id, long? before, CancellationToken ct) =>
            Json(await _options.Sessions.LatestEventsAsync(id, before is > 0 ? before : null, ct).ConfigureAwait(false)));
        // The images of a timeline, by an id the server finds in the records of the session, never by a path: a saved copy of
        // the session, or a picture of the disk that an answer shows. They never change: the phone keeps them.
        api.MapGet("/sessions/{id}/images/{imageId}", async (string id, string imageId, HttpContext context, CancellationToken ct) =>
            Image(context, await _options.Sessions.Images.SavedAsync(id, imageId, ct).ConfigureAwait(false)));
        api.MapGet("/sessions/{id}/linked-images/{seq:long}/{index:int}", async (string id, long seq, int index, HttpContext context, CancellationToken ct) =>
            Image(context, await _options.Sessions.Images.LinkedAsync(id, seq, index, ct).ConfigureAwait(false)));
        // A file an answer links, a page at a time: the server finds the link in that answer, whatever the phone names.
        api.MapGet("/sessions/{id}/file", async (string id, long? seq, string? link, int? offset, int? before, CancellationToken ct) =>
            Json(await _options.Sessions.Files.ReadAsync(id, seq, link, offset, before, ct).ConfigureAwait(false)));
        // A data file that a chart of a message names, below the folder of the session: the server finds the chart in that message.
        api.MapGet("/sessions/{id}/chart-data", async (string id, long? seq, string? path, CancellationToken ct) =>
            Json(await _options.Sessions.Files.ReadChartDataAsync(id, seq, path, ct).ConfigureAwait(false)));
        api.MapGet("/sessions/{id}/choices", async (string id, CancellationToken ct) => Json(await _options.Api.ChoicesAsync(id, ct).ConfigureAwait(false)));
        api.MapPost("/sessions/{id}/provider", async (string id, HttpRequest request, CancellationToken ct) =>
            await BodyAsync(request, ct).ConfigureAwait(false) is { } body ? Json(await _options.Api.ProviderAsync(id, body, ct).ConfigureAwait(false)) : Invalid());
        api.MapGet("/sessions/{id}/jobs", async (string id, CancellationToken ct) => Json(await _options.Api.JobsAsync(id, ct).ConfigureAwait(false)));
        api.MapGet("/sessions/{id}/jobs/{jobId}", async (string id, string jobId, CancellationToken ct) => Json(await _options.Api.JobAsync(id, jobId, false, ct).ConfigureAwait(false)));
        api.MapPost("/sessions/{id}/jobs/{jobId}/stop", async (string id, string jobId, CancellationToken ct) => Json(await _options.Api.JobAsync(id, jobId, true, ct).ConfigureAwait(false)));
        api.MapGet("/projects", async (CancellationToken ct) => Json(await _options.Api.ProjectsAsync(ct).ConfigureAwait(false)));
        api.MapGet("/tiers", async (string? project, CancellationToken ct) => Json(await _options.Api.TierOptionsAsync(project, ct).ConfigureAwait(false)));
        api.MapGet("/options", async (CancellationToken ct) => Json(await _options.Api.OptionsAsync(ct).ConfigureAwait(false)));
        api.MapPost("/sessions", async (HttpRequest request, CancellationToken ct) =>
        {
            var actions = await LocalActionsAsync(request, ct).ConfigureAwait(false);
            return await PromptBodyAsync(request, async body => await actions.CreateAsync(body, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        });
        api.MapPost("/sessions/{id}/prompt", async (string id, HttpRequest request, CancellationToken ct) =>
        {
            var actions = await LocalActionsAsync(request, ct).ConfigureAwait(false);
            return await PromptBodyAsync(request, body => actions.PromptAsync(id, body, ct), ct).ConfigureAwait(false);
        });
        // A prompt that waits can be taken back: from the queue of the session, or from the run it was steered into.
        api.MapGet("/sessions/{id}/queue", async (string id, CancellationToken ct) => Json(await _options.Api.QueueAsync(id, ct).ConfigureAwait(false)));
        api.MapPost("/sessions/{id}/queue/{itemId}/remove", async (string id, string itemId, CancellationToken ct) => Json(await _options.Api.UnqueueAsync(id, itemId, ct).ConfigureAwait(false)));
        api.MapPost("/sessions/{id}/steer/{withdrawalId}/withdraw", async (string id, string withdrawalId, CancellationToken ct) => Json(await _options.Api.UnsteerAsync(id, withdrawalId, ct).ConfigureAwait(false)));
        // One tool call, read when the phone opens it: the timeline only says what each call works on.
        api.MapGet("/sessions/{id}/tools/{activityId}", async (string id, string activityId, long? since, CancellationToken ct) =>
            Json(await _options.Api.ToolAsync(id, activityId, since, ct).ConfigureAwait(false)));
        api.MapGet("/sessions/{id}/tools/{activityId}/output", async (string id, string activityId, long? since, int? offset, int? before, CancellationToken ct) =>
            Json(await _options.Api.ToolOutputAsync(id, activityId, since, offset, before, ct).ConfigureAwait(false)));
        api.MapPost("/sessions/{id}/abort", async (string id, CancellationToken ct) => Json(await _options.Api.AbortAsync(id, ct).ConfigureAwait(false)));
        api.MapGet("/sessions/{id}/archive-children", async (string id, CancellationToken ct) => Json(await _options.Api.ArchiveChildrenAsync(id, ct).ConfigureAwait(false)));
        api.MapPost("/sessions/{id}/archive", async (string id, bool? withChildren, CancellationToken ct) => Json(await _options.Api.ArchiveAsync(id, withChildren == true, ct).ConfigureAwait(false)));
        api.MapPost("/sessions/{id}/restore", async (string id, CancellationToken ct) => Json(await _options.Api.RestoreAsync(id, ct).ConfigureAwait(false)))
            .WithMetadata(new AllowArchivedWrite());
        api.MapPost("/sessions/{id}/rename", async (string id, HttpRequest request, CancellationToken ct) =>
            await BodyAsync(request, ct).ConfigureAwait(false) is { } body ? Json(await _options.Api.RenameAsync(id, body, ct).ConfigureAwait(false)) : Invalid());
        api.MapPost("/sessions/{id}/delete", async (string id, CancellationToken ct) => Json(await _options.Api.DeleteAsync(id, ct).ConfigureAwait(false)));
        api.MapGet("/sessions/{id}/ask", async (string id, CancellationToken ct) => Json(await _options.Asks.GetAsync(id, ct).ConfigureAwait(false)));
        api.MapGet("/sessions/{id}/ask/file", async (string id, string? ask, CancellationToken ct) => Json(await _options.Asks.ReadFileAsync(id, ask, ct).ConfigureAwait(false)));
        api.MapPost("/sessions/{id}/ask/answer", async (string id, HttpRequest request, CancellationToken ct) =>
            await BodyAsync(request, ct).ConfigureAwait(false) is { } body ? Json(await _options.Asks.AnswerAsync(id, body, ct).ConfigureAwait(false)) : Invalid());
        api.MapPost("/sessions/{id}/ask/cancel", async (string id, HttpRequest request, CancellationToken ct) =>
            await BodyAsync(request, ct).ConfigureAwait(false) is { } body ? Json(await _options.Asks.CancelAsync(id, body, ct).ConfigureAwait(false)) : Invalid());
        api.MapGet("/sessions/{id}/permissions", async (string id, CancellationToken ct) => Json(await _options.Permissions.GetAsync(id, ct).ConfigureAwait(false)));
        api.MapPost("/sessions/{id}/permissions/resolve", async (string id, HttpRequest request, CancellationToken ct) =>
            await BodyAsync(request, ct).ConfigureAwait(false) is { } body ? Json(await _options.Permissions.ResolveAsync(id, body, ct).ConfigureAwait(false)) : Invalid());
        api.MapPost("/sessions/{id}/takeover", async (string id, CancellationToken ct) => Json(await _options.Permissions.TakeOverAsync(id, ct).ConfigureAwait(false)));
        api.MapGet("/automations/waiting", async (CancellationToken ct) => Json(await _options.Api.WaitingAsync(ct).ConfigureAwait(false)));
        api.MapPost("/automations/takeover", async (HttpRequest request, CancellationToken ct) =>
            await BodyAsync(request, ct).ConfigureAwait(false) is { } body ? Json(await _options.Api.TakeOverRunAsync(body, ct).ConfigureAwait(false)) : Invalid());

        // A diagram to open in a tab of its own, at a link that needs no sign-in: a new tab of an app installed on iOS opens in
        // Safari, which has neither the app's cookie nor its storage. The link is a random id, kept two hours.
        api.MapPost("/diagrams", async (HttpRequest request, CancellationToken ct) =>
        {
            var body = await BodyAsync(request, ct, MaximumDiagram).ConfigureAwait(false);
            if (MobileAlta.Text(body, "svg") is not { } svg || !svg.TrimStart().StartsWith("<svg", StringComparison.Ordinal)) return Invalid();
            var url = "/d/" + _diagrams.Add(svg, Color(body, "background"), Color(body, "text"), MobileAlta.Flag(body, "dark"));
            return Json(new JsonObject { ["url"] = url });
        });
        app.MapGet("/d/{id}", (string id, HttpContext context) =>
        {
            if (_diagrams.Get(id) is not { } page) return Results.NotFound();
            context.Response.Headers.ContentSecurityPolicy = DiagramPolicy;
            return Results.Text(page, "text/html; charset=utf-8");
        });

        // Server-sent events: the state of each session as it changes. The page opens the stream again when it closes.
        api.MapGet("/events", StreamAsync);
    }

    /// <summary>What this computer says it offers when it serves its tasks and its plans: the page shows them only then.</summary>
    internal const string WorkItemsFeature = "work-items";

    // The tasks and the plans of this computer, of the projects the phone keeps to: ?project=a&project=b (and ?status=closed
    // for done plans and kept done or dismissed tasks). Each route finds the project among those the phone sees before it reads
    // or changes anything.
    private void MapWorkItems(RouteGroupBuilder api)
    {
        api.MapGet("/work", async (string[]? project, string? status, CancellationToken ct) =>
            status is null or "open" or "closed"
                ? Json(await _options.Api.WorkItemsAsync(project, status == "closed", ct).ConfigureAwait(false))
                : Invalid());
        api.MapGet("/work/{projectId}/{kind}/{id}", async (string projectId, string kind, string id, CancellationToken ct) =>
            Json(await _options.Api.WorkItemAsync(projectId, kind, id, ct).ConfigureAwait(false), UnknownWorkItem));
        api.MapPost("/work/{projectId}/{kind}/{id}/act", async (string projectId, string kind, string id, HttpRequest request, CancellationToken ct) =>
            await BodyAsync(request, ct).ConfigureAwait(false) is { } body
                ? Json(await _options.Api.ActOnWorkItemAsync(projectId, kind, id, body, ct).ConfigureAwait(false), UnknownWorkItem) : Invalid());
        api.MapPost("/work/{projectId}/{kind}/{id}/start", async (string projectId, string kind, string id, HttpRequest request, CancellationToken ct) =>
        {
            var actions = await LocalActionsAsync(request, ct).ConfigureAwait(false);
            return await BodyAsync(request, ct).ConfigureAwait(false) is { } body
                ? Json(await actions.StartWorkItemAsync(projectId, kind, id, body, ct).ConfigureAwait(false), UnknownWorkItem) : Invalid();
        });
    }

    private async Task<MobileApi> LocalActionsAsync(HttpRequest request, CancellationToken cancellationToken)
        => _options.Machines is { } machines && await machines.OpenAsync(MobileMachines.Local, cancellationToken, ActionId(request)).ConfigureAwait(false) is { } page
            ? page.Api : _options.Api;

    private async Task<IResult?> LocalMoveAsync(string id, CancellationToken cancellationToken)
    {
        if (_options.Machines is not { } machines || await machines.LocalMoveAsync(id, cancellationToken).ConfigureAwait(false) is not { } moved) return null;
        // A moved session keeps its local space boundary. Offer only its recorded device, after opt-in and a fresh
        // check of the destination session's space. Names and duplicate ids never choose a host.
        if (await _options.Sessions.FindAsync(id, cancellationToken).ConfigureAwait(false) is null) return Results.NotFound();
        var destination = machines.Enabled && moved.MachineId is { } device && await machines.OpenAsync(device, cancellationToken).ConfigureAwait(false) is { } page
            && page.Machine.State == "online" && await page.Sessions.FindAsync(id, cancellationToken).ConfigureAwait(false) is not null ? moved.MachineId : null;
        return Results.Json(new JsonObject
        {
            ["code"] = "not_on_this_machine", ["error"] = "This session moved to another machine.",
            ["machineId"] = destination, ["sessionId"] = id, ["machine"] = destination is null ? null : moved.Machine,
        }, statusCode: StatusCodes.Status409Conflict);
    }

    private async Task StreamAsync(HttpContext context)
    {
        _options.Machines?.ReconcileScope();
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        using var following = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var channel = _options.Live.Subscribe();
        var machine = context.Request.Query["machine"].ToString();
        var session = context.Request.Query["session"].ToString();
        var display = _options.Machines is { } machines && MobileApi.IsId(machine) && MobileApi.IsId(session)
            ? machines.FollowSessionAsync(machine, session, following.Token) : Task.CompletedTask;
        try
        {
            await context.Response.WriteAsync("retry: 3000\n\n", context.RequestAborted).ConfigureAwait(false);
            await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
            await foreach (var original in channel.Reader.ReadAllAsync(context.RequestAborted).ConfigureAwait(false))
            {
                if (!Authorized(context)) break;
                var frame = original;
                if (frame.StartsWith("event: session\ndata: ", StringComparison.Ordinal))
                {
                    var state = JsonNode.Parse(frame["event: session\ndata: ".Length..].Trim()) as JsonObject;
                    if (state is null) continue;
                    var visible = _options.Machines is { } router
                        ? await router.MayReadFrameAsync(state, context.RequestAborted).ConfigureAwait(false)
                        : MobileAlta.Text(state, "id") is { } id && await _options.Sessions.FindAsync(id, context.RequestAborted).ConfigureAwait(false) is not null;
                    if (!visible) continue;
                    state["machineId"] ??= MobileMachines.Local;
                    frame = $"event: session\ndata: {state.ToJsonString()}\n\n";
                }

                await context.Response.WriteAsync(frame, context.RequestAborted).ConfigureAwait(false);
                await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { /* The phone left. */ }
        finally
        {
            await following.CancelAsync().ConfigureAwait(false);
            _options.Live.Unsubscribe(channel);
            try { await display.ConfigureAwait(false); }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _options.Logger.Debug("Mobile: the remote session display ended.");
            }
        }
    }

    // A body larger than the small limit carries files: one such prompt at a time is read, written for alta and handed over,
    // which bounds what the uploads hold in memory. A prompt of text never waits for one.
    private async Task<IResult> PromptBodyAsync(HttpRequest request, Func<MobilePromptBody, Task<JsonObject?>> handle, CancellationToken cancellationToken)
    {
        var large = request.ContentLength is not { } length || length > MaximumBody;
        if (large) await _uploads.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var body = await MobilePromptBody.ReadAsync(request, MaximumPromptBody, cancellationToken).ConfigureAwait(false);
            return body is null ? Invalid() : Json(await handle(body).ConfigureAwait(false));
        }
        finally
        {
            if (large) _uploads.Release();
        }
    }

    // The two routes that carry a prompt's files. Every other route keeps the server's small limit.
    private static bool IsPromptBody(PathString path)
    {
        var text = path.Value ?? "";
        return text.Equals("/api/sessions", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("/api/sessions/", StringComparison.OrdinalIgnoreCase) && text.EndsWith("/prompt", StringComparison.OrdinalIgnoreCase);
    }

    private static Task AllowPromptBodyAsync(HttpContext context, RequestDelegate next)
    {
        if (HttpMethods.IsPost(context.Request.Method) && IsPromptBody(context.Request.Path))
        {
            var feature = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
            if (feature is { IsReadOnly: false }) feature.MaxRequestBodySize = MaximumPromptBody;
        }

        return next(context);
    }

    // Every answer: no cache unless a file says otherwise, no sniffing, no referrer, no frame. A request that names another
    // host than this computer is refused: a page of another site that resolves its name to the loopback address gets nothing.
    private async Task GuardAsync(HttpContext context, RequestDelegate next)
    {
        var headers = context.Response.Headers;
        headers.CacheControl = "no-store";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers.XFrameOptions = "DENY";
        if (!AllowedHost(context.Request.Host))
        {
            context.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
            return;
        }

        await next(context).ConfigureAwait(false);
    }

    private bool AllowedHost(HostString host)
    {
        if (!host.HasValue) return false;
        if (IsLoopback(host.Host)) return host.Port == _options.Port;
        return _options.Hosts().Contains(host.ToUriComponent(), StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsLoopback(string host) => host is "127.0.0.1" or "localhost" or "[::1]";

    // The key of a phone, in its cookie or as a bearer token; the pairing token only signs in.
    private static IResult Image(HttpContext context, MobileImage? image)
    {
        if (image is null) return Results.NotFound();
        context.Response.Headers.CacheControl = "private, max-age=86400, immutable";
        context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        return Results.Bytes(image.Bytes, image.MediaType);
    }

    private bool Authorized(HttpContext context) => Phone(context) is not null;

    private string? Phone(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && _options.Access.IsPhone(header[7..].Trim())) return header[7..].Trim();
        var cookie = context.Request.Cookies[PhoneCookieName];
        return _options.Access.IsPhone(cookie) ? cookie : null;
    }

    private async Task<IResult> FileAsync(HttpContext context, string path, string? policy, CancellationToken cancellationToken)
    {
        if (await _options.Files.ReadAsync(path, cancellationToken).ConfigureAwait(false) is not { } file) return Results.NotFound();
        context.Response.Headers.CacheControl = file.Immutable ? "public, max-age=31536000, immutable" : "no-cache";
        if (policy is not null) context.Response.Headers.ContentSecurityPolicy = policy;
        return Results.Bytes(file.Content, file.ContentType);
    }

    // A JSON object posted by the page; a form or another type is refused, which also keeps the forms of other sites out.
    private static async Task<JsonObject?> BodyAsync(HttpRequest request, CancellationToken cancellationToken, long maximum = MaximumBody)
    {
        if (request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) != true || request.ContentLength > maximum) return null;
        try
        {
            using var limited = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await request.Body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (limited.Length + read > maximum) return null;
                limited.Write(buffer, 0, read);
            }

            return JsonNode.Parse(limited.ToArray()) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private const string UnknownWorkItem = "Unknown work item.";

    // What alta gave: null is a session (or a work item) the phone does not see, an answer that holds nothing but its error is
    // refused, and the rest is the answer, with the error of a part of it (a list that one space could not give) beside what was read.
    private static IResult Json(JsonObject? value, string unknown = "Unknown session.")
        => value is null ? Error(StatusCodes.Status404NotFound, unknown)
            : Results.Text(value.ToJsonString(), "application/json", statusCode: value.Count == 1 && value["error"] is JsonValue ? StatusCodes.Status400BadRequest : StatusCodes.Status200OK);

    private static IResult Invalid() => Error(StatusCodes.Status400BadRequest, "The request is not valid.");

    private sealed class AllowArchivedWrite;

    private static IResult ArchivedWrite() => Error(StatusCodes.Status409Conflict, "Restore the archived session before changing it.");

    private static IResult Error(int status, string message) => Results.Text(new JsonObject { ["error"] = message }.ToJsonString(), "application/json", statusCode: status);

    private static string? Color(JsonObject? body, string name) => MobileAlta.Text(body, name) is { } color && HexColor().IsMatch(color) ? color : null;

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex HexColor();

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        var app = Interlocked.Exchange(ref _app, null);
        if (app is null) return;
        await _following.CancelAsync().ConfigureAwait(false);
        _options.Live.CloseListeners();
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await app.StopAsync(patience.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The requests that did not end in time are dropped.
        }

        await app.DisposeAsync().ConfigureAwait(false);
        await _changes.ConfigureAwait(false);
        _following.Dispose();
    }

    private sealed class QuietLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
