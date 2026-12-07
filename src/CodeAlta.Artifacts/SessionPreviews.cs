using System.Security.Cryptography;

namespace CodeAlta.Artifacts;

/// <summary>What a session showed its user: an artifact, or a plain document of a project.</summary>
/// <param name="Id">The id of the preview: 128 random bits in hexadecimal.</param>
/// <param name="SessionId">The session that showed it.</param>
/// <param name="Folder">The folder of the artifact, or the one of the plain document.</param>
/// <param name="Document">The name of the plain document; null for an artifact.</param>
/// <param name="Title">What it is called.</param>
/// <param name="ShownAt">When the session showed it last.</param>
/// <param name="PhysicalFolder">Where the folder really was when the session showed it, every link followed.</param>
public sealed record SessionPreview(string Id, string SessionId, string Folder, string? Document, string Title, DateTimeOffset ShownAt, string PhysicalFolder)
{
    /// <summary>
    /// Tells whether the folder is still the one the session showed: a folder that leads elsewhere since (it, or a folder
    /// above it, became a link) is not what was shown, and nothing of it is given.
    /// </summary>
    /// <returns><see langword="true"/> when it is.</returns>
    public bool IsStillThere()
    {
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
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentException.ThrowIfNullOrEmpty(title);
        var full = Path.GetFullPath(folder);
        var physical = CodeAlta.Core.IO.PhysicalPath.Resolve(full);
        lock (_gate)
        {
            var known = _previews.FindIndex(preview => preview.SessionId == sessionId && preview.Folder == full && preview.Document == document);
            var shown = new SessionPreview(known >= 0 ? _previews[known].Id : Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)), sessionId, full, document, title,
                _time.GetUtcNow(), physical);
            if (known >= 0) _previews.RemoveAt(known);
            _previews.Add(shown);
            while (_previews.Count(preview => preview.SessionId == sessionId) > MaximumPerSession) _previews.RemoveAt(_previews.FindIndex(preview => preview.SessionId == sessionId));
            if (_previews.Count > Maximum) _previews.RemoveRange(0, _previews.Count - Maximum);
            return shown;
        }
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
