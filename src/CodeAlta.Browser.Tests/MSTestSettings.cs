// Browser processes compete with the other test assemblies on CI. Only two tests drive browsers at once.
[assembly: Parallelize(Workers = 2, Scope = ExecutionScope.MethodLevel)]

namespace CodeAlta.Browser.Tests;

[TestClass]
public sealed class MSTestSettings
{
    [AssemblyCleanup]
    public static Task CloseBrowsersAsync() => BrowserTestHost.CloseIdleAsync();
}
