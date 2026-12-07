using System.Net;
using System.Net.NetworkInformation;
using CodeAlta.Core.Processes;

namespace CodeAlta.Orchestration.Jobs;

/// <summary>
/// Says which background job of a session serves a port of the loopback of this computer: the server a session started
/// with <c>alta job start</c> is the shell of that job or a program the shell started, however many programs are
/// between them (<c>npm</c>, <c>dotnet watch</c>).
/// </summary>
/// <remarks>
/// Nothing is remembered: a port can change hands at any time, and a job can end. A server whose parents ended (started
/// detached, or by a container engine) is of no job. A socket the system counts on the port without telling its process
/// (one of another user, where the system hides them) is of no job either, and nothing is said of the port then.
/// </remarks>
public static class SessionJobPorts
{
    /// <summary>Finds the running job of a session that serves a port.</summary>
    /// <param name="jobs">The jobs of the host.</param>
    /// <param name="sessionId">The session.</param>
    /// <param name="host">The host a page connects to: <c>localhost</c> or an address of the loopback.</param>
    /// <param name="port">The port.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <returns>
    /// The job, when every program that listens where a page at the host and the port connects is of a running job of
    /// the session; null when nothing listens there, or when a program of no such job does.
    /// </returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public static Task<SessionJob?> FindAsync(SessionJobService jobs, string sessionId, string host, int port, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(sessionId);
        return FindAsync(jobs.List(sessionId), host, port, PortListeners.ListAsync, static processId => ProcessParents.Ancestors(processId),
            static () => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners(), cancellationToken);
    }

    /// <summary>Finds the running job that serves a port, among the jobs of a session, with what the system tells given.</summary>
    /// <param name="jobs">The jobs of the session.</param>
    /// <param name="host">The host a page connects to.</param>
    /// <param name="port">The port.</param>
    /// <param name="listeners">Lists the sockets that listen on a port.</param>
    /// <param name="ancestors">Lists the parents of a process, the nearest first.</param>
    /// <param name="endpoints">Lists every address and port a socket of TCP listens on, whatever its process.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <returns>The job, or null.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public static async Task<SessionJob?> FindAsync(IReadOnlyList<SessionJob> jobs, string host, int port,
        Func<int?, CancellationToken, Task<IReadOnlyList<PortListener>>> listeners, Func<int, IReadOnlyList<int>> ancestors, Func<IReadOnlyList<IPEndPoint>> endpoints,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(listeners);
        ArgumentNullException.ThrowIfNull(ancestors);
        ArgumentNullException.ThrowIfNull(endpoints);
        var running = jobs.Where(static job => job.State == SessionJobState.Running && job.ProcessId is > 0).ToList();
        if (running.Count == 0 || port is <= 0 or > 65535) return null;
        var reached = (await listeners(port, cancellationToken).ConfigureAwait(false)).Where(listener => listener.Port == port && PortListeners.Reaches(listener.Address, host)).ToList();
        // A socket the system counts there and names no process for could be the one that answers.
        foreach (var endpoint in endpoints())
        {
            if (endpoint.Port == port && PortListeners.Reaches(endpoint.Address.ToString(), host) && !reached.Any(listener => PortListeners.IsAt(listener.Address, endpoint.Address))) return null;
        }

        var processes = reached.Select(static listener => listener.ProcessId).Distinct().ToList();
        SessionJob? owner = null;
        foreach (var process in processes)
        {
            var parents = ancestors(process);
            // One program of no job of the session that listens there too could be the one that answers.
            if (running.FirstOrDefault(job => job.ProcessId == process || parents.Contains(job.ProcessId!.Value)) is not { } job) return null;
            owner ??= job;
        }

        return owner;
    }
}
