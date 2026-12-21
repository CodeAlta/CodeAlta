using System.Text.Json;
using CodeAlta.Acp;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Acp;

/// <summary>
/// The sign-in of an ACP agent, through the ways it lists when it starts (<c>authMethods</c>): one it runs itself
/// (<c>authenticate</c>, which may open a browser), a command the user runs in a terminal, or variables of its environment the
/// user gives (<c>env_var</c>, an API key), which the host keeps as secrets and writes to the <c>env</c> of the provider.
/// </summary>
internal sealed class AcpAccount(string probeDirectory, IAcpConnectionFactory connectionFactory) : IPluginProviderAccount
{
    private static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(5);

    public async Task<IReadOnlyList<PluginProviderSignInMethod>> GetSignInMethodsAsync(PluginProviderSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var agent = AcpAgentSettings.Read(settings);
        await using var client = await StartAsync(agent, cancellationToken).ConfigureAwait(false);
        var initialize = JsonSerializer.SerializeToElement(client.InitializeResponse, AcpClient.CreateJsonSerializerOptions());
        return CreateMethods(agent, AcpAgentQuirks.For(agent).SignInMethods(AcpAgentCapabilities.Read(initialize)));
    }

    public async Task SignInAsync(PluginProviderSettings settings, string methodId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(methodId);
        var agent = AcpAgentSettings.Read(settings);
        await using var client = await StartAsync(agent, cancellationToken).ConfigureAwait(false);
        try
        {
            await client.SendRequestAsync<AuthenticateRequest, AuthenticateResponse>(
                    "authenticate",
                    new AuthenticateRequest { MethodId = new AuthMethodId { Value = methodId } },
                    SignInTimeout,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AcpJsonRpcException or TimeoutException or AcpConnectionClosedException)
        {
            throw new InvalidOperationException($"{settings.DisplayName} could not sign in: {ex.Message}", ex);
        }
    }

    /// <summary>Maps the ways to sign in an agent lists.</summary>
    internal static IReadOnlyList<PluginProviderSignInMethod> CreateMethods(AcpAgentSettings agent, IReadOnlyList<JsonElement> methods)
    {
        var quirks = AcpAgentQuirks.For(agent);
        var launch = quirks.ResolveLaunch(agent);
        var result = new List<PluginProviderSignInMethod>();
        foreach (var method in methods)
        {
            if (AcpJson.GetString(method, "id") is not { Length: > 0 } id)
            {
                continue;
            }

            var label = AcpJson.GetString(method, "name") ?? id;
            var description = AcpJson.GetString(method, "description");
            IReadOnlyList<string>? command = null;
            IReadOnlyDictionary<string, string>? environment = null;
            if (string.Equals(AcpJson.GetString(method, "type"), "env_var", StringComparison.Ordinal))
            {
                // The agent reads these variables when it starts: the user gives their values, which the agent is started with.
                result.Add(new PluginProviderSignInMethod(id, label, description)
                {
                    Variables = ReadVariables(method),
                    EnvironmentSetting = AcpAgentSettings.EnvironmentKey,
                    VariablesPage = Uri.TryCreate(AcpJson.GetString(method, "link"), UriKind.Absolute, out var link) && link.Scheme == Uri.UriSchemeHttps ? link : null,
                });
                continue;
            }

            if (AcpJson.TryGetObject(method, "_meta", out var meta) && AcpJson.TryGetObject(meta, "terminal-auth", out var terminal) &&
                AcpJson.GetString(terminal, "command") is { Length: > 0 } metaCommand)
            {
                // An agent that names the command of its sign-in: forward only non-secret isolation variables.
                command = [metaCommand, .. ReadStrings(terminal, "args")];
                environment = MergeEnvironment(launch.IsolationEnvironment, null);
                label = AcpJson.GetString(terminal, "label") ?? label;
            }
            else if (string.Equals(AcpJson.GetString(method, "type"), "terminal", StringComparison.Ordinal))
            {
                // The agent signs in when it is run in a terminal with the arguments of the method, in the place of
                // the ones that start the protocol.
                var signInArgs = quirks.TerminalSignInArguments(agent, launch, [.. PackageArguments(agent)], [.. ReadStrings(method, "args")]);
                command = [agent.Command, .. signInArgs];
                environment = MergeEnvironment(launch.IsolationEnvironment, ReadMap(method, "env"));
            }

            result.Add(new PluginProviderSignInMethod(id, label, description) { TerminalCommand = command, TerminalEnvironment = environment });
        }

        return result;
    }

    private async Task<AcpClient> StartAsync(AcpAgentSettings agent, CancellationToken cancellationToken)
    {
        var executable = agent.ResolveExecutable() ?? throw new InvalidOperationException($"{agent.Command} was not found.");
        var launch = AcpAgentQuirks.For(agent).ResolveLaunch(agent);
        Directory.CreateDirectory(probeDirectory);
        if (launch.DataDirectory is { } dataDirectory)
        {
            Directory.CreateDirectory(dataDirectory);
        }

        AcpClient? client = null;
        try
        {
            client = await connectionFactory.StartAsync(
                    new AcpConnectionRequest(executable, launch.Arguments, launch.Environment, probeDirectory,
                        agent.UsesPackageRunner ? TimeSpan.FromMinutes(10) : TimeSpan.FromMinutes(2)),
                    message =>
                    {
                        if (message.RequestId is { } requestId)
                        {
                            _ = client?.RespondWithErrorAsync(requestId, AcpErrorCodes.MethodNotFound, "CodeAlta is only signing in.");
                        }
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            return client;
        }
        catch (Exception ex) when (ex is AcpConnectionClosedException or TimeoutException or IOException or System.ComponentModel.Win32Exception && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"{agent.CommandName} could not be started: {ex.Message}", ex);
        }
    }

    private static IReadOnlyDictionary<string, string>? MergeEnvironment(
        IReadOnlyDictionary<string, string> isolation,
        IReadOnlyDictionary<string, string>? methodEnvironment)
    {
        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in isolation)
        {
            if (IsSafeEnvironmentEntry(name, value))
            {
                merged[name] = value;
            }
        }

        if (methodEnvironment is { Count: > 0 })
        {
            foreach (var (name, value) in methodEnvironment)
            {
                if (IsSafeEnvironmentEntry(name, value))
                {
                    merged[name] = value;
                }
            }
        }

        return merged.Count == 0 ? null : merged;
    }

    private static bool IsSafeEnvironmentEntry(string name, string value)
    {
        if (string.IsNullOrEmpty(name) || !(char.IsAsciiLetter(name[0]) || name[0] == '_'))
        {
            return false;
        }

        for (var i = 1; i < name.Length; i++)
        {
            if (!(char.IsAsciiLetterOrDigit(name[i]) || name[i] == '_'))
            {
                return false;
            }
        }

        return !value.AsSpan().ContainsAny('\r', '\n', '\0');
    }

    // The arguments of a package runner up to its package (npx --yes @scope/agent@1.0): the agent itself, without the
    // arguments that start the protocol.
    private static IEnumerable<string> PackageArguments(AcpAgentSettings agent)
    {
        if (!agent.UsesPackageRunner)
        {
            yield break;
        }

        foreach (var argument in agent.Arguments)
        {
            yield return argument;
            if (!argument.StartsWith('-'))
            {
                yield break;
            }
        }
    }

    // The variables of an env_var method: vars [{ name, label, secret, optional }], or the one varName of its first drafts.
    private static IReadOnlyList<PluginProviderSignInVariable> ReadVariables(JsonElement method)
    {
        var variables = new List<PluginProviderSignInVariable>();
        if (AcpJson.TryGetArray(method, "vars", out var array))
        {
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || AcpJson.GetString(item, "name") is not { Length: > 0 } name) continue;
                variables.Add(new PluginProviderSignInVariable(name, AcpJson.GetString(item, "label"))
                {
                    Secret = !item.TryGetProperty("secret", out var secret) || secret.ValueKind != JsonValueKind.False,
                    Optional = item.TryGetProperty("optional", out var optional) && optional.ValueKind == JsonValueKind.True,
                });
            }
        }
        else if (AcpJson.GetString(method, "varName") is { Length: > 0 } single)
        {
            variables.Add(new PluginProviderSignInVariable(single, null));
        }

        return variables;
    }

    private static IEnumerable<string> ReadStrings(JsonElement element, string name)
        => AcpJson.TryGetArray(element, name, out var array)
            ? array.EnumerateArray().Where(static item => item.ValueKind == JsonValueKind.String).Select(static item => item.GetString()!)
            : [];

    private static IReadOnlyDictionary<string, string>? ReadMap(JsonElement element, string name)
        => AcpJson.TryGetObject(element, name, out var map)
            ? map.EnumerateObject().Where(static property => property.Value.ValueKind == JsonValueKind.String).ToDictionary(static property => property.Name, static property => property.Value.GetString()!)
            : null;
}
