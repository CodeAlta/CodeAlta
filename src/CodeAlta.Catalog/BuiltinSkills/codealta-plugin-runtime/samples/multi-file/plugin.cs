#:include "helpers/**/*.cs"
#:exclude "helpers/Ignored.cs"
using CodeAlta.Plugins.Abstractions;

[Plugin("multi-file", DisplayName = "Multi-File Sample", Description = "Splits a source plugin across multiple C# files with #:include and #:exclude.")]
public sealed class MultiFileSamplePlugin : PluginBase
{
    public override IEnumerable<PluginCommandContribution> GetCommands()
    {
        var hostName = Context.Host.ApplicationName;
        yield return Command.Prompt("multi-file", "Runs a command backed by an included C# file.", async (_, cancellationToken) =>
        {
            var message = await MultiFileFormatter.FormatGreetingAsync(hostName, cancellationToken);
            return PluginCommandResult.Message(message);
        });
    }
}
