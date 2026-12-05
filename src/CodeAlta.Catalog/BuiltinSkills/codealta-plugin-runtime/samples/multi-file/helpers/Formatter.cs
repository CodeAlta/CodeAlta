internal static class MultiFileFormatter
{
    public static async ValueTask<string> FormatGreetingAsync(string hostName, CancellationToken cancellationToken)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        return $"Hello from multi-file plugin on {hostName}.";
    }
}
