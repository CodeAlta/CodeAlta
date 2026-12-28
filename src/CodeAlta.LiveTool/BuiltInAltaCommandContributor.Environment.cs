using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Core.Processes;
using CodeAlta.Orchestration.Runtime;
using XenoAtom.CommandLine;
using Command = XenoAtom.CommandLine.Command;

namespace CodeAlta.LiveTool;

// `alta environment`: the environment variables of the application, which its sessions, jobs and terminals inherit, and
// those a session sets for itself.
internal sealed partial class BuiltInAltaCommandContributor
{
    private static readonly AltaCommandPolicy[] EnvironmentPolicies = [Mutating("environment reload"), Mutating("environment set"), Mutating("environment unset")];

    private static Command CreateEnvironmentCommand(AltaCommandContext context)
    {
        var group = Group("environment", "Read the environment variables of the system again after an installer or the user changed them, or set one for this session.");
        var reload = Leaf("reload", "Apply the environment variables saved in Windows (of the computer and of the user) to CodeAlta, without a restart.");
        reload.Add(async (_, _) => await HandleEnvironmentReloadAsync(context).ConfigureAwait(false));
        AddHelpText(reload,
            "It prints an `alta.environment.reloaded` record with the names of the variables that were updated (added or changed) and removed, never their values.",
            "New sessions, jobs, terminals, and unsandboxed built-in shell commands started afterwards inherit the new variables at once. Already-running programs (an open session's agent program, MCP servers, sandbox worker, running commands and terminals) keep the environment they started with: an open session reattaches at the first prompt it receives while it is idle, while a running turn and the prompts of its queue stay on the current attachment. To run a command with the new variables at once in an external agent session, use `alta job start`.",
            "A saved value replaces the one CodeAlta has. Variables and Path folders that came from the program that started CodeAlta stay.",
            "An API key that a provider reads from a variable is read again by `alta provider refresh`.",
            "It is not available on macOS and Linux yet.");
        group.Add(reload);
        group.Add(CreateEnvironmentSetCommand(context));
        group.Add(CreateEnvironmentUnsetCommand(context));
        return group;
    }

    private static Command CreateEnvironmentSetCommand(AltaCommandContext context)
    {
        string? name = null, value = null;
        var command = Leaf("set", "Set an environment variable for what this session starts, until CodeAlta ends. Nothing is saved, and no other session gets it.");
        command.Add("<name>", "The name of the variable.", text => name = text);
        command.Add("<value>", "Its value: text, with `${env:NAME}` for a variable as the session has it now.", text => value = text);
        command.Add(async (_, _) => await HandleEnvironmentSetAsync(context, name, value, unset: false).ConfigureAwait(false));
        AddHelpText(command,
            "The jobs and terminals this session starts have it at once. Its agent and its commands have it from the first prompt the session receives while it is idle: until then, set it in the command that needs it, or use `alta job start`. MCP servers do not get it.",
            "At that prompt the agent program starts again: the commands it left running in the background end.",
            "It stays after `alta environment reload`. A secret is refused: the user sets it in the environment of the project.",
            "Examples: `alta environment set VULKAN_SDK C:\\VulkanSDK\\1.4.370.0`; `alta environment set Path \"C:\\VulkanSDK\\1.4.370.0\\Bin;${env:Path}\"`.");
        return command;
    }

    private static Command CreateEnvironmentUnsetCommand(AltaCommandContext context)
    {
        string? name = null;
        var command = Leaf("unset", "Take back a variable set with `alta environment set`: the session has the one of its project or of CodeAlta again, if any.");
        command.Add("<name>", "The name of the variable.", text => name = text);
        command.Add(async (_, _) => await HandleEnvironmentSetAsync(context, name, null, unset: true).ConfigureAwait(false));
        AddHelpText(command, "`changed` is false when this session had not set it.", "Example: `alta environment unset VULKAN_SDK`.");
        return command;
    }

    private static async Task<int> HandleEnvironmentSetAsync(AltaCommandContext context, string? name, string? value, bool unset)
    {
        var path = unset ? "alta environment unset" : "alta environment set";
        // A session changes its own environment alone: no option names another one.
        if (NormalizeOptionalText(context.Caller.SourceSessionId) is not { } sessionId)
            return UsageError(context, "usage.missingSession", "The variable belongs to the session that calls, and no session does.", path);
        // A command the user reviews would run with a variable they did not see in it, such as NODE_OPTIONS.
        if (ReviewsCommands(context))
            return PermissionDenied(context, "environment.setDenied", "The user reviews the commands of this session: it cannot change the environment they run in. Set the variable in each command that needs it.");
        if (await ShellTurnedOffAsync(context).ConfigureAwait(false))
            return PermissionDenied(context, "environment.shellDisabled", ShellTurnedOffMessage("change the environment of commands"));
        if (!context.TryGetRequired<SessionRuntimeService>(nameof(SessionRuntimeService), out var runtime)) return AltaExitCodes.ServiceUnavailable;
        if (NormalizeOptionalText(name) is not { } variable || !SpaceJiraIdentity.IsVariableName(variable))
            return UsageError(context, "usage.invalidVariable", $"'{name}' is not the name of a variable: letters, digits and _.", path);
        if (!unset)
        {
            if (SessionProcessEnvironment.VariableProblem(variable, value) is { } problem) return UsageError(context, "usage.invalidVariable", problem, path);
            var environment = AgentProcessEnvironment.Empty;
            if (SpaceCliProfile.References(value!).Count > 0)
            {
                var identity = await runtime.GetSessionIdentityAsync(sessionId, context.CancellationToken).ConfigureAwait(false);
                if (identity.SharedSecretVariables.Count > 0 || identity.ProjectSecretVariables.Count > 0)
                {
                    IReadOnlyCollection<string> secretVariables = [.. identity.SharedSecretVariables, .. identity.ProjectSecretVariables];
                    if (SessionProcessEnvironment.VariableProblem(variable, value, secretVariables) is { } secretProblem)
                        return UsageError(context, "usage.invalidVariable", secretProblem, path);
                }

                environment = await runtime.GetSessionProcessEnvironmentAsync(sessionId, context.CancellationToken).ConfigureAwait(false);
            }

            value = SessionProcessEnvironment.ResolveValue(value!, environment, out var missing);
            if (value is null) return UsageError(context, "usage.unknownVariable", $"{missing}, which the value names, is not set.", path);
        }

        var changed = runtime.SetSessionVariable(sessionId, variable, unset ? null : value);
        // Without the value, which the conversation already has.
        AltaJsonlWriter.WriteRecord(context.Stdout, new
        {
            type = unset ? "alta.environment.unset" : "alta.environment.set",
            version = 1,
            correlationId = context.CorrelationId,
            sessionId,
            name = variable,
            changed,
        });
        return AltaExitCodes.Success;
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
