using System.Diagnostics;

namespace CodeAlta.Core.Processes;

/// <summary>What a short program of the system writes, read whole: <c>lsof</c>, <c>ps</c>, <c>netstat</c>.</summary>
public static class ProcessOutput
{
    /// <summary>Runs a program through <see cref="ProcessRunner"/> and gives what it wrote.</summary>
    /// <param name="program">The program, found on <c>PATH</c>.</param>
    /// <param name="arguments">Its arguments.</param>
    /// <param name="timeout">How long it may run: it is ended then.</param>
    /// <param name="cancellationToken">Ends the wait, and the program.</param>
    /// <returns>Its standard output; null when the program is not there, did not start or ran out of time.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static async Task<string?> ReadAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(program);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        try
        {
            var run = await ProcessRunner.RunAsync(start, timeout, cancellationToken).ConfigureAwait(false);
            // The program is not there, or did not answer in time.
            return run.Status == ProcessRunStatus.Exited ? run.StandardOutput : null;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException)
        {
            return null;
        }
    }
}
