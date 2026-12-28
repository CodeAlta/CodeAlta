using CodeAlta.Catalog.Storage;

namespace CodeAlta.Catalog.Worktrees;

/// <summary>
/// Lets one change at a time into a repository, whichever service makes it: a commit of the Git view, the creation of a
/// worktree for a session or the removal of one. All the checkouts of a repository share one turn, however their folders
/// are written: through a link, or in another case where the volume does not tell case apart.
/// </summary>
/// <remarks>Share one instance through <see cref="CatalogOptions.RepositoryMutations"/> rather than static data. Another process is held back by the locks of git alone.</remarks>
public sealed class RepositoryMutations
{
    private readonly Lock _gate = new();

    // The turn of a repository, for as long as somebody has it or waits for it.
    private readonly Dictionary<string, Turn> _turns = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets what identifies the repository a folder is in: the physical path of the git folder its checkouts share, in one
    /// case where its volume does not tell case apart.
    /// </summary>
    /// <param name="folder">A folder of a checkout; one that is in no repository identifies itself.</param>
    /// <returns>The key, compared as it is.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> is blank or not a path.</exception>
    public static string KeyOf(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        var physical = CheckoutPaths.Physical(GitWorktreeService.FindCommonDirectory(folder) ?? folder);
        return ReferenceEquals(CheckoutPaths.ComparerOf(physical), StringComparer.OrdinalIgnoreCase) ? physical.ToUpperInvariant() : physical;
    }

    /// <summary>Waits for the turn to change a repository.</summary>
    /// <param name="folder">A folder of one of its checkouts.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>The turn, given back when it is disposed.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> is blank or not a path.</exception>
    /// <exception cref="OperationCanceledException">The token was canceled.</exception>
    public async Task<IDisposable> EnterAsync(string folder, CancellationToken cancellationToken)
    {
        var key = KeyOf(folder);
        var turn = Join(key);
        try
        {
            await turn.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Leave(key, turn);
            throw;
        }

        return new Lease(this, key, turn);
    }

    /// <summary>Takes the turn to change a repository when nobody has it.</summary>
    /// <param name="folder">A folder of one of its checkouts.</param>
    /// <returns>The turn, given back when it is disposed; null while another change runs.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> is blank or not a path.</exception>
    public IDisposable? TryEnter(string folder)
    {
        var key = KeyOf(folder);
        var turn = Join(key);
        if (turn.Gate.Wait(0)) return new Lease(this, key, turn);
        Leave(key, turn);
        return null;
    }

    private Turn Join(string key)
    {
        lock (_gate)
        {
            if (!_turns.TryGetValue(key, out var turn)) _turns[key] = turn = new();
            turn.Users++;
            return turn;
        }
    }

    private void Leave(string key, Turn turn)
    {
        lock (_gate)
        {
            if (--turn.Users == 0) _turns.Remove(key);
        }
    }

    private sealed class Turn
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int Users { get; set; }
    }

    private sealed class Lease(RepositoryMutations owner, string key, Turn turn) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            turn.Gate.Release();
            owner.Leave(key, turn);
        }
    }
}
