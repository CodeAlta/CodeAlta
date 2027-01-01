using CodeAlta.ModelServers;
using CodeAlta.ModelServers.Hardware;
using CodeAlta.Testing;

namespace CodeAlta.Tests.ModelServers;

[TestClass]
public sealed class ModelHostHardwareTests
{
    [TestMethod]
    public async Task TheHardware_IsGivenOnceItWasRead_WithoutReadingItAgain()
    {
        using var temp = TestTempDirectory.Create();
        var runs = 0;
        await using var host = new ModelHost(new ModelHostOptions
        {
            SharedRoot = Path.Combine(temp.Path, "shared"), InstanceRoot = Path.Combine(temp.Path, "instance"),
            Probe = new HardwareProbe((_, _, _) => { Interlocked.Increment(ref runs); return Task.FromResult<string?>(null); }, temp.Path),
        });

        var asked = host.GetHardwareAsync(CancellationToken.None);
        Assert.IsFalse(asked.IsCompleted, "nothing was read yet");
        var read = await host.RefreshHardwareAsync(CancellationToken.None);
        var after = runs;
        Assert.AreSame(read, await asked.WithinAsync(TestTime.Seconds(10)));
        Assert.AreSame(read, await host.GetHardwareAsync(CancellationToken.None));
        Assert.AreEqual(after, runs);
    }

    [TestMethod]
    public async Task HardwareThatCannotBeRead_HoldsNobodyUp()
    {
        using var temp = TestTempDirectory.Create();
        await using var host = new ModelHost(new ModelHostOptions
        {
            SharedRoot = Path.Combine(temp.Path, "shared"), InstanceRoot = Path.Combine(temp.Path, "instance"),
        }, static _ => Task.FromException<HardwareInventory>(new IOException("no")));

        var asked = host.GetHardwareAsync(CancellationToken.None);
        await Assert.ThrowsExactlyAsync<IOException>(() => host.RefreshHardwareAsync(CancellationToken.None));
        Assert.IsEmpty((await asked.WithinAsync(TestTime.Seconds(10))).Gpus);
    }
}
