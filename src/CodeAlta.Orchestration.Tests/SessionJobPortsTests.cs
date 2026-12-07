using CodeAlta.Core.Processes;
using CodeAlta.Orchestration.Jobs;

namespace CodeAlta.Orchestration.Tests;

/// <summary>Which background job of a session serves a port of the loopback.</summary>
[TestClass]
public sealed class SessionJobPortsTests
{
    private static SessionJob Job(string id, int? processId, SessionJobState state = SessionJobState.Running)
        => new() { Id = id, SessionId = "session", Command = "npm run dev", Folder = Path.GetTempPath(), State = state, ProcessId = processId };

    private static Func<int?, CancellationToken, Task<IReadOnlyList<PortListener>>> Listening(params PortListener[] listeners)
        => (_, _) => Task.FromResult<IReadOnlyList<PortListener>>(listeners);

    [TestMethod]
    public async Task TheServerOfAJob_IsItsShellOrAProgramBelowIt_HoweverManyAreBetween()
    {
        var token = CancellationToken.None;
        // 500 is the shell of the job; it started npm (510), which started cmd (520), which started node (530).
        var parents = new Dictionary<int, int[]> { [530] = [520, 510, 500, 1], [520] = [510, 500, 1], [900] = [1] };
        IReadOnlyList<int> Ancestors(int id) => parents.GetValueOrDefault(id, []);
        SessionJob[] jobs = [Job("job-a", 500), Job("job-b", 700)];

        Assert.AreEqual("job-a", (await SessionJobPorts.FindAsync(jobs, "localhost", 5173, Listening(new PortListener(530, "127.0.0.1", 5173)), Ancestors, token))?.Id);
        Assert.AreEqual("job-a", (await SessionJobPorts.FindAsync(jobs, "localhost", 5173, Listening(new PortListener(500, "*", 5173)), Ancestors, token))?.Id, "the shell itself");
        // Both families of one server.
        Assert.AreEqual("job-a", (await SessionJobPorts.FindAsync(jobs, "localhost", 5173, Listening(new PortListener(530, "127.0.0.1", 5173), new PortListener(530, "[::1]", 5173)), Ancestors, token))?.Id);

        // A program of no job of the session: another one of the computer, or one that listens there beside the server.
        Assert.IsNull(await SessionJobPorts.FindAsync(jobs, "localhost", 5432, Listening(new PortListener(900, "127.0.0.1", 5432)), Ancestors, token));
        Assert.IsNull(await SessionJobPorts.FindAsync(jobs, "localhost", 5173, Listening(new PortListener(530, "127.0.0.1", 5173), new PortListener(900, "[::1]", 5173)), Ancestors, token));
        // Nothing listens there, or only on an address a page of the loopback does not reach, or on another port.
        Assert.IsNull(await SessionJobPorts.FindAsync(jobs, "localhost", 5173, Listening(), Ancestors, token));
        Assert.IsNull(await SessionJobPorts.FindAsync(jobs, "localhost", 5173, Listening(new PortListener(530, "192.168.1.20", 5173)), Ancestors, token));
        Assert.IsNull(await SessionJobPorts.FindAsync(jobs, "localhost", 5173, Listening(new PortListener(530, "127.0.0.1", 5174)), Ancestors, token));
        Assert.IsNull(await SessionJobPorts.FindAsync(jobs, "[::1]", 5173, Listening(new PortListener(530, "127.0.0.1", 5173)), Ancestors, token));
        Assert.IsNull(await SessionJobPorts.FindAsync(jobs, "localhost", 0, Listening(new PortListener(530, "*", 0)), Ancestors, token));

        // A job that ended serves nothing, whatever took the id of its shell; neither does one whose process is not known.
        Assert.IsNull(await SessionJobPorts.FindAsync([Job("job-a", 500, SessionJobState.Succeeded)], "localhost", 5173, Listening(new PortListener(530, "127.0.0.1", 5173)), Ancestors, token));
        Assert.IsNull(await SessionJobPorts.FindAsync([Job("job-a", null)], "localhost", 5173, Listening(new PortListener(530, "127.0.0.1", 5173)), Ancestors, token));
    }
}
