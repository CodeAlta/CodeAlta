using CodeAlta.Core.Processes;
using XenoAtom.CommandLine;
using Command = XenoAtom.CommandLine.Command;

namespace CodeAlta.LiveTool;

// `alta environment`: the environment variables of the application, which its sessions, jobs and terminals inherit.
internal sealed partial class BuiltInAltaCommandContributor
{
    private static readonly AltaCommandPolicy[] EnvironmentPolicies = [Mutating("environment reload")];

    private static Command CreateEnvironmentCommand(AltaCommandContext context)
    {
        var group = Group("environment", "Read the environment variables of the system again, after an installer or the user changed them.");
        var reload = Leaf("reload", "Apply the environment variables saved in Windows (of the computer and of the user) to CodeAlta, without a restart.");
        reload.Add(async (_, _) => await HandleEnvironmentReloadAsync(context).ConfigureAwait(false));
        AddHelpText(reload,
            "It prints an `alta.environment.reloaded` record with the names of the variables that were updated (added or changed) and removed, never their values.",
            "What starts afterwards has the new variables: sessions, jobs, terminals. An open session, this one included, gets them at the first prompt it receives while it is idle; a running turn and the prompts of its queue keep the old ones. To use them at once in this session, start the command with `alta job start`.",
            "A saved value replaces the one CodeAlta has. Variables and Path folders that came from the program that started CodeAlta stay.",
            "An API key that a provider reads from a variable is read again by `alta provider refresh`.",
            "It is not available on macOS and Linux yet.");
        group.Add(reload);
        return group;
    }

    private static async Task<int> HandleEnvironmentReloadAsync(AltaCommandContext context)
    {
        // It restarts the agent of every open session, and changes what the commands the user reviews run.
        if (ReviewsCommands(context))
            return PermissionDenied(context, "environment.reloadDenied", "The user reviews the commands of this session: it cannot reload the environment variables. Ask the user to choose Reload system variables in Settings > Secrets and environment > Environment.");
        if (await ShellTurnedOffAsync(context).ConfigureAwait(false))
            return PermissionDenied(context, "environment.shellDisabled", ShellTurnedOffMessage("reload the environment variables"));
        var result = context.Services.Get<IAltaSystemEnvironment>()?.Reload();
        if (result is not { Status: SystemEnvironmentReloadStatus.Reloaded })
        {
            var (code, message) = result?.Status == SystemEnvironmentReloadStatus.ReadFailed
                ? ("environment.readFailed", "The environment variables of the system could not be read. Nothing was changed.")
                : ("environment.notSupported", "The environment variables of the system cannot be reloaded on this system yet. Restart CodeAlta to use new ones.");
            AltaJsonlWriter.WriteError(context.Stderr, context.CorrelationId, code, AltaExitCodes.ServiceUnavailable, message);
            return AltaExitCodes.ServiceUnavailable;
        }

        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = "alta.environment.reloaded",
            version = 1,
            correlationId = context.CorrelationId,
            updated = result.Updated,
            removed = result.Removed,
        });
        return AltaExitCodes.Success;
    }
}
