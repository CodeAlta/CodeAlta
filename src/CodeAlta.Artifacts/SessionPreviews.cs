using System.Security.Cryptography;

namespace CodeAlta.Artifacts;

/// <summary>A web app a session showed: the server one of its background jobs runs on the loopback of this computer.</summary>
/// <param name="Scheme"><c>http</c> or <c>https</c>.</param>
/// <param name="Host">The host the session named: <c>localhost</c> or an address of the loopback.</param>
/// <param name="Port">The port the server listens on.</param>
/// <param name="Entry">The path and the query the app starts at, from <c>/</c>.</param>
/// <param name="JobId">The background job that served the port when the session showed it.</param>
public sealed record SessionWebApp(string Scheme, string Host, int Port, string Entry, string JobId)
{
    /// <summary>The longest path and query an app starts at.</summary>
    public const int MaximumEntryLength = 2048;

    /// <summary>Gets the origin of the app, as a browser of this computer names it: <c>http://localhost:5173</c>.</summary>
    public string Origin => $"{Scheme}://{(Host.Contains(':', StringComparison.Ordinal) ? $"[{Host}]" : Host)}:{Port.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
}

/// <summary>What a session showed its user: an artifact, a plain document of a project, or a web app.</summary>
/// <param name="Id">The id of the preview: 128 random bits in hexadecimal.</param>
/// <param name="SessionId">The session that showed it.</param>
/// <param name="Folder">The folder of the artifact, or the one of the plain document; empty for a web app.</param>
/// <param name="Document">The name of the plain document; null for an artifact.</param>
/// <param name="Title">What it is called.</param>
/// <param name="ShownAt">When the session showed it last.</param>
/// <param name="PhysicalFolder">Where the folder really was when the session showed it, every link followed.</param>
public sealed record SessionPreview(string Id, string SessionId, string Folder, string? Document, string Title, DateTimeOffset ShownAt, string PhysicalFolder)
{
    /// <summary>Gets the web app the preview is; null for the files of a folder.</summary>
    public SessionWebApp? WebApp { get; init; }

    /// <summary>
    /// Tells whether the folder is still the one the session showed: a folder that leads elsewhere since (it, or a folder
    /// above it, became a link) is not what was shown, and nothing of it is given. A web app has no folder.
    /// </summary>
    /// <returns><see langword="true"/> when it is.</returns>
    public bool IsStillThere()
    {
        if (WebApp is not null) return false;
        try
        {
            return string.Equals(CodeAlta.Core.IO.PhysicalPath.Resolve(Folder), PhysicalFolder, StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>
/// What the sessions of this host showed with <c>alta artifact open</c>, kept so that a person who follows a session
/// from another computer opens it there: the machine answers the browser of that computer for these folders only
/// (<see cref="ArtifactBrowserPages"/>), and for nothing a session did not show.
/// </summary>
/// <remarks>
/// Kept while the host runs, and bounded: a session keeps its last <see cref="MaximumPerSession"/> previews, the host
/// <see cref="Maximum"/>; the oldest go first. A session that shows the same artifact again keeps its preview, so that a
/// page already opened elsewhere goes on.
/// </remarks>
public sealed class SessionPreviews
{
    /// <summary>The most previews one session keeps.</summary>
    public const int MaximumPerSession = 8;

    /// <summary>The most previews the host keeps.</summary>
    public const int Maximum = 256;

    /// <summary>The longest title another computer lists a preview under.</summary>
    public const int MaximumTitleLength = 256;

    private readonly Lock _gate = new();
    // Oldest first.
    private readonly List<SessionPreview> _previews = [];
    private readonly TimeProvider _time;

    /// <summary>Creates the previews of a host.</summary>
    /// <param name="time">The clock; null for the one of the system.</param>
    public SessionPreviews(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>Records what a session showed.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="folder">The folder of the artifact, or the one of the plain document.</param>
    /// <param name="document">The name of the plain document; null for an artifact.</param>
    /// <param name="title">What it is called.</param>
    /// <returns>The preview: the one the session already had of it, or a new one.</returns>
    /// <exception cref="ArgumentException">A value is empty.</exception>
    /// <exception cref="IOException">The folder cannot be reached.</exception>
    public SessionPreview Show(string sessionId, string folder, string? document, string title)
        => Show(sessionId, folder, document, title, null);

    /// <summary>Records a file preview only if the caller may publish the physical folder that will be served.</summary>
    /// <exception cref="UnauthorizedAccessException">The caller may not publish the resolved folder.</exception>
    public SessionPreview Show(string sessionId, string folder, string? document, string title, Func<string, bool>? canPublish)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentException.ThrowIfNullOrEmpty(title);
        var full = Path.GetFullPath(folder);
        var physical = CodeAlta.Core.IO.PhysicalPath.Resolve(full);
        if (canPublish is not null && !canPublish(physical)) throw new UnauthorizedAccessException("The session may not publish this folder.");
        lock (_gate)
        {
            var known = _previews.FindIndex(preview => preview.SessionId == sessionId && preview.WebApp is null && preview.Folder == full && preview.Document == document);
            return Keep(known, new SessionPreview(known >= 0 ? _previews[known].Id : NewId(), sessionId, full, document, title, _time.GetUtcNow(), physical));
        }
    }

    /// <summary>Records a web app a session showed.</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="app">The app.</param>
    /// <param name="title">What it is called.</param>
    /// <returns>The preview: the one the session already had of that server, or a new one.</returns>
    /// <exception cref="ArgumentException">A value is empty.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="app"/> is null.</exception>
    public SessionPreview ShowWebApp(string sessionId, SessionWebApp app, string title)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        ArgumentNullException.ThrowIfNull(app);
        ArgumentException.ThrowIfNullOrEmpty(title);
        lock (_gate)
        {
            var known = _previews.FindIndex(preview => preview.SessionId == sessionId && preview.WebApp?.Origin == app.Origin);
            var id = known >= 0 && _previews[known].WebApp?.JobId == app.JobId ? _previews[known].Id : NewId();
            return Keep(known, new SessionPreview(id, sessionId, "", null, title, _time.GetUtcNow(), "") { WebApp = app });
        }
    }

    private static string NewId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    // Puts a preview last, in the place of the one it renews, and drops the oldest beyond the limits. Under the gate.
    private SessionPreview Keep(int known, SessionPreview shown)
    {
        if (known >= 0) _previews.RemoveAt(known);
        _previews.Add(shown);
        while (_previews.Count(preview => preview.SessionId == shown.SessionId) > MaximumPerSession) _previews.RemoveAt(_previews.FindIndex(preview => preview.SessionId == shown.SessionId));
        if (_previews.Count > Maximum) _previews.RemoveRange(0, _previews.Count - Maximum);
        return shown;
    }

    /// <summary>Lists what a session showed, the last first.</summary>
    /// <param name="sessionId">The session.</param>
    /// <returns>Its previews.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sessionId"/> is null.</exception>
    public IReadOnlyList<SessionPreview> Of(string sessionId)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        lock (_gate) return [.. _previews.Where(preview => preview.SessionId == sessionId).Reverse()];
    }

    /// <summary>Finds a preview by its id.</summary>
    /// <param name="id">The id.</param>
    /// <returns>The preview, or <see langword="null"/> when no session shows it any more.</returns>
    public SessionPreview? Find(string? id)
    {
        lock (_gate) return _previews.Find(preview => preview.Id == id);
    }

    /// <summary>Forgets what a session showed, once the session is deleted.</summary>
    /// <param name="sessionId">The session.</param>
    public void Forget(string sessionId)
    {
        lock (_gate) _previews.RemoveAll(preview => preview.SessionId == sessionId);
    }
}
